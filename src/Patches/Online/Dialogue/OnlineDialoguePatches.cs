using HarmonyLib;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Network;
using System.Collections.Generic;
using System.Reflection;
using Steamworks;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Patches for dialogue synchronization in online co-op.
    /// Allows both players to see the same dialogue (if close) and either can advance it.
    /// Speech bubbles appear above the player who advanced the dialogue.
    ///
    /// Bug fixes over previous implementation:
    /// 1. Uses DoAnimations prefix/postfix instead of LazyInput.GetKeyDown — catches mouse clicks
    ///    (the game checks Input.GetMouseButtonDown(0) directly, bypassing LazyInput)
    /// 2. Only broadcasts when bubble actually starts disappearing (not on typewriter skip)
    /// 3. Fixed MultiAnswerGUI reflection field names (_answers not _buttons, _answer_id not _answer)
    /// </summary>
    [HarmonyPatch]
    public partial class OnlineDialoguePatches
    {
        // Multi-answer choices are applied by invoking OnChosen directly, so they
        // need an explicit echo guard. Speech-bubble ForceHide does not: it runs
        // outside DoAnimations and therefore cannot look like a local transition
        // to the prefix/postfix pair below.
        private static int applyingRemoteDialogueChoiceDepth;
        internal static bool IsApplyingRemoteDialogueChoice =>
            applyingRemoteDialogueChoiceDepth > 0;

        // The price guard (PlayerParamSyncPatches.RemoveSmartRes_Prefix) cannot reference this class: three suites compile
        // it without the dialogue patches. Harmony runs this once per patch class before it patches, so the signal is in place
        // before any dialogue can be applied. It never vetoes the class.
        [HarmonyPrepare]
        internal static bool RegisterObserverSpendSignal()
        {
            ObserverSpendSignals.RegisterApplyingRemoteChoice(() => IsApplyingRemoteDialogueChoice);
            return true;
        }
        private static bool applyingRemoteAnswerPresentation;
        private static MultiAnswerGUI remoteAnswerPresentation;
        private static CSteamID remoteAnswerSender = CSteamID.Nil;
        private static CharacterActorContext remoteAnswerActor;
        private static ulong remoteAnswerMenuOwnerSteamId;
        private static ulong remoteAnswerGeneration;
        private static RemoteDialoguePresentationLifetime remoteAnswerLifetime =>
            retainedNativeChoiceMenu.ReadOnlyAnswerLifetime;
        private static readonly Dictionary<ulong, CharacterActorContext>
            remoteAnswerChoiceActors =
                new Dictionary<ulong, CharacterActorContext>();
        private static readonly List<MultiAnswerOptionGUI>
            remoteAnswerOptions = new List<MultiAnswerOptionGUI>();
        private static readonly List<string> remoteAnswerIds =
            new List<string>();
        private static int remoteAnswerHoverIndex = -1;
        private static int localAnswerHoverIndex = -1;
        // The free answer menu of this player's own dialogue that a participant
        // answers: the player whose click advanced the last line. This player's
        // own input does not choose on it.
        private static MultiAnswerGUI lineSpeakerChoiceMenu;
        private static CSteamID lineSpeakerChooser = CSteamID.Nil;
        // Whether the shown read-only menu, or this player's own current menu,
        // takes a price or gives a reward. Such a menu stays with the dialogue
        // owner, whose inventory the game charges.
        private static bool remoteAnswerHasCost;
        private static bool currentMenuHasCost;
        private static float lastForwardedChoiceAt = float.NegativeInfinity;
        private static MultiAnswerGUI blockedRemoteChoiceMenu;
        private static MultiAnswerGUI locallyClaimedRemoteChoiceMenu;
        private static ulong locallyClaimedRemoteChoiceOwnerSteamId;
        private static ulong locallyClaimedRemoteChoiceGeneration;
        private static int locallyClaimedRemoteChoiceIndex = -1;
        private static string locallyClaimedRemoteChoiceText;
        private static MultiAnswerOptionGUI locallyClaimedRemoteChoiceOption;
        private static CharacterActorContext locallyClaimedRemoteChoiceOwnerActor;
        private static CharacterActorContext locallyClaimedRemoteChoiceChooserActor;
        private static readonly RetainedDialogueNativeMenuPolicy
            retainedNativeChoiceMenu =
                new RetainedDialogueNativeMenuPolicy();
        private static MultiAnswerGUI remoteChoiceMenu =>
            retainedNativeChoiceMenu.Menu as MultiAnswerGUI;
        private static ulong remoteChoiceMenuOwnerSteamId =>
            retainedNativeChoiceMenu.OwnerSteamId;
        private static CharacterActorContext remoteChoiceMenuOwnerActor =>
            retainedNativeChoiceMenu.OwnerActor as CharacterActorContext;
        private static ulong remoteChoiceMenuGeneration =>
            retainedNativeChoiceMenu.Generation;
        private static IReadOnlyList<string> remoteChoiceMenuAnswerIds =>
            retainedNativeChoiceMenu.AnswerIds;
        private static readonly Dictionary<ulong, CharacterActorContext>
            remoteChoiceMenuActors =
                new Dictionary<ulong, CharacterActorContext>();
        private static readonly List<MultiAnswerOptionGUI>
            remoteChoiceMenuOptions =
                new List<MultiAnswerOptionGUI>();
        private const int MaxRemoteChoiceOwners = 16;
        private const int MaxRemoteChoiceDiagnostics = 16;
        private static int remoteChoiceDiagnosticCount;
        private static readonly FieldInfo CurrentAnswerGuiField =
            AccessTools.Field(typeof(MultiAnswerGUI), "_current");
        private static readonly FieldInfo AnswersField =
            AccessTools.Field(typeof(MultiAnswerGUI), "_answers");
        private static readonly FieldInfo AnswerIdField =
            AccessTools.Field(typeof(MultiAnswerOptionGUI), "_answer_id");
        private static readonly FieldInfo AnswerButtonField =
            AccessTools.Field(typeof(MultiAnswerOptionGUI), "_button");
        private static readonly FieldInfo AnswerWidgetField =
            AccessTools.Field(typeof(MultiAnswerOptionGUI), "_widget");
        private static readonly FieldInfo AnswerCanBePickedField =
            AccessTools.Field(typeof(MultiAnswerOptionGUI), "_can_be_picked");
        private static readonly FieldInfo AnswerStartSizeField =
            AccessTools.Field(typeof(MultiAnswerOptionGUI), "_start_size");
        private static readonly FieldInfo AnswerFocusDeltaField =
            AccessTools.Field(typeof(MultiAnswerOptionGUI), "_focus_delta_size");
        private static readonly FieldInfo AnswerDefaultColorField =
            AccessTools.Field(typeof(MultiAnswerOptionGUI), "_default_color");
        private static readonly FieldInfo AnswerDataField =
            AccessTools.Field(typeof(MultiAnswerOptionGUI), "_answer_data");

        // The receipt of the paid click whose native option is running, from the option guard to its finalizer. The
        // first OnChosen prefix and the hand-off prefix take its hand-off: from then on no guard may veto the branch.
        private static DialoguePaidChoiceClaim activePaidChoice;

        public sealed class LocalChoiceExecutionState : System.IDisposable
        {
            private CharacterActorScope actorScope;
            internal DialogueBranchSyncPatches.CallbackLease BranchCallback;
            internal DialoguePaidChoiceClaim PaidChoice;

            public LocalChoiceExecutionState(CharacterActorScope actorScope)
            {
                this.actorScope = actorScope;
            }

            public void Dispose()
            {
                CharacterActorScope scope = actorScope;
                actorScope = null;
                try
                {
                    BranchCallback?.Dispose();
                }
                finally
                {
                    BranchCallback = null;
                    scope?.Dispose();
                }
            }
        }

        public sealed class MultiAnswerPresentationState
        {
            public CharacterActorScope ActorScope;
            public bool RegisterAdmittedRemoteActors;
            public CSteamID RemoteChoiceSender = CSteamID.Nil;
            public CharacterActorContext RemoteChoiceActor;
            public ulong MenuOwnerSteamId;
            public CharacterActorContext MenuOwnerActor;
            public ulong MenuGeneration;
            public bool RequireGeneratedLifetime;
            public List<string> ExpectedAnswerIds;
            public CSteamID LineSpeakerChooser = CSteamID.Nil;
        }

        /// <summary>
        /// Track when local player initiates a dialogue via interaction
        /// </summary>
        // Ownership: this is an observer only. OnlineInteractionPatches and
        // LocalCoopDialoguePatches may suppress/route interactions before this runs;
        // only successful interactions by the real local online player are broadcast.
        [HarmonyPatch(typeof(InteractionComponent), "Interact")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        public static void InteractionComponent_Interact_Postfix(
            InteractionComponent __instance,
            bool __result,
            WorldGameObject ____target_obj)
        {
            if (!__result)
                return;

            if (!IsRealLocalOnlinePlayer(__instance?.wgo))
                return;

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return;

            var dialogueSync = DialogueSync.Instance;
            if (dialogueSync == null)
                return;

            // InteractionComponent also handles doors, teleports, containers, and
            // work objects. Treating every successful interaction as dialogue leaves
            // IsInSyncedDialogue stuck after non-dialogue scripts such as Teleport.
            // Actual speech can still establish an implicit session on its first
            // advance, so only NPC targets should eagerly open a dialogue session.
            WorldGameObject target = ____target_obj ?? __instance.nearest;
            if (target?.obj_def == null || !target.obj_def.IsNPC())
                return;

            // The outer component returns true even when the inner NPC interaction
            // was rejected or only emitted a contextual refusal. Require a fresh
            // exact admission receipt, not merely a previously active NPC lane.
            // Approved client Donkey execution announces its session separately.
            if (NpcInteractionSyncPatches
                .ShouldSuppressPendingDialogueStart(target))
                return;

            string npcId = target.obj_id ?? "unknown";
            CoopMod.Logger.LogInfo($"[OnlineDialogue] Local player interacted with {npcId}");
            dialogueSync.NotifyDialogueStart(npcId);
        }

        private static bool IsRealLocalOnlinePlayer(WorldGameObject wgo)
        {
            if (wgo == null || !wgo.is_player)
                return false;

            return MainGame.me?.player != null && wgo == MainGame.me.player;
        }

        /// <summary>
        /// Enter the synchronous portion of a remotely applied choice. The
        /// caller owns the lifetime so exceptions before or during OnChosen do
        /// not leak the echo-suppression context into a later local choice.
        /// </summary>
        public static System.IDisposable BeginRemoteChoiceApplication()
        {
            int previousDepth = applyingRemoteDialogueChoiceDepth;
            if (applyingRemoteDialogueChoiceDepth < int.MaxValue)
                applyingRemoteDialogueChoiceDepth++;
            return new RemoteChoiceApplicationScope(previousDepth);
        }

        private sealed class RemoteChoiceApplicationScope : System.IDisposable
        {
            private readonly int previousDepth;
            private bool disposed;

            public RemoteChoiceApplicationScope(int previousDepth)
            {
                this.previousDepth = previousDepth;
            }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                applyingRemoteDialogueChoiceDepth = previousDepth < 0
                    ? 0
                    : previousDepth;
            }
        }

        /// <summary>
        /// Patch MultiAnswerGUI to track when player makes a choice.
        /// Fixed: uses correct field names from decompiled code:
        ///   - MultiAnswerGUI._answers (not _buttons) — List&lt;MultiAnswerOptionGUI&gt;
        ///   - MultiAnswerOptionGUI._answer_id (not _answer) — string
        /// </summary>
        [HarmonyPatch(typeof(MultiAnswerGUI), "OnChosen")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool MultiAnswerGUI_OnChosen_LifetimeGuard(
            string answer,
            out LocalChoiceExecutionState __state)
        {
            __state = null;
            if (applyingRemoteDialogueChoiceDepth > 0)
                return true;
            if (IsAnsweredByRemoteChooser(GetCurrentMultiAnswer()))
            {
                LogRemoteChoiceRejection(
                    "this menu is answered by the player the last line was advanced by");
                return false;
            }
            // The native option has debited a paid answer before it reaches this first guard. Whatever the claim looks
            // like now, nothing below may veto the branch of a paid click: the payment and the branch are one unit.
            if (TakePaidHandoff(answer, atGuard: true))
                return true;
            MultiAnswerGUI menu = GetCurrentMultiAnswer();
            if (IsLocallyClaimedRemoteChoiceHandoff(menu, answer))
                return true;
            if (ShouldBlockCurrentChoiceMenuInput())
                return false;

            if (!TryGetCurrentMenuLifetime(
                    menu,
                    out ulong menuOwnerSteamId,
                    out ulong menuGeneration))
            {
                return !ShouldBlockCurrentChoiceMenuInput();
            }
            if (menuOwnerSteamId != SteamUser.GetSteamID().m_SteamID)
            {
                LogRemoteChoiceRejection(
                    "remote-owned GUI callback lacked an option-level claim");
                return false;
            }

            int uniqueIndex = -1;
            for (int i = 0; i < remoteChoiceMenuAnswerIds.Count; i++)
            {
                if (!string.Equals(
                        remoteChoiceMenuAnswerIds[i],
                        answer,
                        System.StringComparison.Ordinal))
                {
                    continue;
                }
                if (uniqueIndex >= 0)
                {
                    LogRemoteChoiceRejection(
                        "direct GUI choice had an ambiguous duplicate id");
                    return false;
                }
                uniqueIndex = i;
            }
            CharacterActorContext chooserActor = null;
            CharacterActorScope chooserScope = null;
            if (uniqueIndex < 0 ||
                uniqueIndex >= remoteChoiceMenuOptions.Count ||
                !TryEnterLocalChoiceActor(
                    out chooserActor,
                    out chooserScope) ||
                !IsActorAdmissionCurrent(
                    chooserActor,
                    SteamUser.GetSteamID().m_SteamID))
            {
                chooserScope?.Dispose();
                LogRemoteChoiceRejection(
                    "direct GUI choice lacked an exact local admission");
                return false;
            }

            locallyClaimedRemoteChoiceMenu = menu;
            locallyClaimedRemoteChoiceOwnerSteamId = menuOwnerSteamId;
            locallyClaimedRemoteChoiceGeneration = menuGeneration;
            locallyClaimedRemoteChoiceIndex = uniqueIndex;
            locallyClaimedRemoteChoiceText = answer;
            locallyClaimedRemoteChoiceOption =
                remoteChoiceMenuOptions[uniqueIndex];
            locallyClaimedRemoteChoiceOwnerActor =
                remoteChoiceMenuOwnerActor;
            locallyClaimedRemoteChoiceChooserActor = chooserActor;
            ConsumeRemoteChoiceMenuOwnership();
            __state = new LocalChoiceExecutionState(chooserScope);
            return true;
        }

        [HarmonyPatch(typeof(MultiAnswerGUI), "OnChosen")]
        [HarmonyPrefix]
        public static bool MultiAnswerGUI_OnChosen_Prefix(
            MultiAnswerGUI __instance,
            string answer,
            ref LocalChoiceExecutionState __state)
        {
            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return true;

            // If this choice is from local input (not remote), notify remote player
            if (applyingRemoteDialogueChoiceDepth > 0)
            {
                CoopMod.Logger.LogInfo(
                    "[OnlineDialogue] Choice was remote-triggered — not echoing back");
                return true;
            }

            // The hand-off of a paid click: the native option has already debited and rewarded, so from here no veto may
            // stop the branch. The hand-off is taken before the claim is even looked at.
            bool paidDebit = TakePaidHandoff(answer, atGuard: false);
            MultiAnswerGUI multiAnswer = GetCurrentMultiAnswer();
            CharacterActorContext claimedChooser =
                locallyClaimedRemoteChoiceChooserActor;
            if (TryTakeLocallyClaimedChoiceHandoff(
                    multiAnswer,
                    answer,
                    out ulong claimedOwnerSteamId,
                    out ulong claimedGeneration,
                    out int claimedIndex))
            {
                try
                {
                    DialogueSync.Instance?.NotifyDialogueChoice(
                        claimedOwnerSteamId,
                        claimedGeneration,
                        claimedIndex,
                        answer);
                    // Capture only the accepted handoff, and only while the
                    // original native callback actually executes. A later
                    // Harmony veto must not leave a cinematic candidate.
                    if (object.ReferenceEquals(__instance, multiAnswer))
                    {
                        if (__state == null)
                            __state = new LocalChoiceExecutionState(null);
                        __state.BranchCallback =
                            DialogueBranchSyncPatches.WrapAcceptedChoice(
                                multiAnswer, claimedOwnerSteamId,
                                claimedGeneration, answer, claimedChooser);
                    }
                    return true;
                }
                catch (System.Exception)
                {
                    if (!DialoguePaidChoicePolicy.BranchMayBeVetoed(paidDebit))
                    {
                        // The price is already taken and the reward given. The branch runs; the observers that missed the
                        // broadcast are the lesser loss.
                        CoopMod.Logger.LogWarning(
                            "[OnlineDialogue] The broadcast of a paid answer failed after its debit; " +
                            "the branch still runs");
                        return true;
                    }

                    LogRemoteChoiceRejection(
                        "claimed choice broadcast failed closed");
                    return false;
                }
            }
            if (!DialoguePaidChoicePolicy.BranchMayBeVetoed(paidDebit))
            {
                // The price is taken but the claim no longer holds (the menu or the admission changed while the native
                // debit ran its callbacks). The branch runs without a broadcast; this path is recorded, not vetoed.
                CoopMod.Logger.LogWarning(
                    "[OnlineDialogue] A paid answer reached its hand-off without a valid claim; " +
                    "the branch runs without a broadcast");
                return true;
            }
            if (multiAnswer == null ||
                !TryGetCurrentMenuLifetime(
                    multiAnswer,
                    out ulong menuOwnerSteamId,
                    out ulong menuGeneration))
            {
                // An unrelated local vanilla menu is not a synchronized grant.
                // Required-but-unbound menus were already suppressed by the
                // highest-priority lifetime guard.
                return !ShouldBlockCurrentChoiceMenuInput();
            }

            bool remoteOwned =
                menuOwnerSteamId != SteamUser.GetSteamID().m_SteamID;
            try
            {
                if (AnswersField == null || AnswerIdField == null)
                    return !remoteOwned;

                var answers = AnswersField.GetValue(multiAnswer)
                    as List<MultiAnswerOptionGUI>;
                if (answers == null)
                    return !remoteOwned;

                for (int i = 0; i < answers.Count; i++)
                {
                    string optionId =
                        AnswerIdField.GetValue(answers[i]) as string;
                    if (!string.Equals(
                            optionId,
                            answer,
                            System.StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (remoteOwned &&
                        !TryConsumeLocallyClaimedRemoteChoice(
                            multiAnswer,
                            menuOwnerSteamId,
                            menuGeneration,
                            i,
                            answer))
                    {
                        LogRemoteChoiceRejection(
                            "remote-owned local input lacked a fresh claim");
                        return false;
                    }

                    CoopMod.Logger.LogInfo(
                        $"[OnlineDialogue] Local player chose option {i}: " +
                        $"{answer} (owner={menuOwnerSteamId}, " +
                        $"menu={menuGeneration})");
                    DialogueSync.Instance?.NotifyDialogueChoice(
                        menuOwnerSteamId,
                        menuGeneration,
                        i,
                        answer);
                    return true;
                }

                LogRemoteChoiceRejection(
                    "chosen answer was absent from the exact menu snapshot");
                return !remoteOwned;
            }
            catch (System.Exception)
            {
                ClearLocallyClaimedRemoteChoice();
                LogRemoteChoiceRejection(
                    "choice notification failed closed");
                return !remoteOwned;
            }
        }

        [HarmonyPatch(typeof(MultiAnswerGUI), "OnChosen")]
        [HarmonyFinalizer]
        public static System.Exception MultiAnswerGUI_OnChosen_ClaimFinalizer(
            System.Exception __exception,
            LocalChoiceExecutionState __state)
        {
            ClearLocallyClaimedRemoteChoice();
            if (__exception != null)
                __state?.BranchCallback?.Cancel();
            __state?.Dispose();
            return __exception;
        }

        /// <summary>
        /// GUI closure is not dialogue completion. Native answer bubbles are not
        /// BaseGUIs, and an observer may close a chest while answers remain visible.
        /// The exact NPC/script completion callbacks own dialogue teardown instead.
        /// </summary>
        [HarmonyPatch(typeof(BaseGUI), "Hide")]
        [HarmonyPostfix]
        public static void BaseGUI_Hide_Postfix(BaseGUI __instance)
        {
            if (remoteChoiceMenu != null &&
                object.ReferenceEquals(__instance, remoteChoiceMenu))
            {
                ClearRemoteChoiceMenuOwnership();
            }
            if (blockedRemoteChoiceMenu != null &&
                object.ReferenceEquals(__instance, blockedRemoteChoiceMenu))
            {
                blockedRemoteChoiceMenu = null;
            }

            if (remoteAnswerPresentation != null &&
                object.ReferenceEquals(__instance, remoteAnswerPresentation))
            {
                ReleaseRemoteAnswerPresentation(remoteAnswerPresentation);
                return;
            }

            if (applyingRemoteAnswerPresentation)
                return;

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return;

            if (TechSync.Instance?.ShouldSuppressDialogueEndForPresentation(__instance) == true)
            {
                CoopMod.Logger.LogInfo($"[OnlineDialogue] Shared {__instance.GetType().Name} closed — preserving active dialogue session");
                return;
            }
        }

        internal static bool HasVisibleLocalDialoguePresentation()
        {
            return GetVisibleLocalDialogueWidgets().Count != 0;
        }

        internal static IReadOnlyCollection<object>
            GetVisibleLocalDialogueWidgets()
        {
            var visible = new List<object>();
            MultiAnswerGUI menu = GetCurrentMultiAnswer();
            if (menu != null && menu.gameObject.activeInHierarchy &&
                !IsRemoteAnswerPresentation(menu))
            {
                visible.Add(menu);
            }

            if (SpeechBubbleGUI.all == null)
                return visible;
            foreach (SpeechBubbleGUI bubble in SpeechBubbleGUI.all.Values)
            {
                if (IsProtectedLocalDialogueBubbleForRecord(
                        bubble,
                        null,
                        null))
                {
                    visible.Add(bubble);
                }
            }
            return visible;
        }

        internal static bool HasVisibleLocalDialoguePresentationFor(
            ulong ownerSteamId,
            CharacterActorContext actor)
        {
            return HasVisibleLocalDialoguePresentationFor(
                ownerSteamId,
                actor,
                null);
        }

        internal static bool HasVisibleLocalDialoguePresentationFor(
            ulong ownerSteamId,
            CharacterActorContext actor,
            RetainedDialogueRecord retainedRecord)
        {
            MultiAnswerGUI menu = GetCurrentMultiAnswer();
            if (menu != null && menu.gameObject.activeInHierarchy &&
                !IsRemoteAnswerPresentation(menu) &&
                !IsVisibleNativeChoiceMenuFor(ownerSteamId, actor))
            {
                return true;
            }

            if (SpeechBubbleGUI.all == null)
                return false;
            foreach (SpeechBubbleGUI bubble in SpeechBubbleGUI.all.Values)
            {
                if (IsProtectedLocalDialogueBubbleForRecord(
                        bubble,
                        retainedRecord,
                        actor))
                {
                    return true;
                }
            }
            return false;
        }

        internal static bool IsVisibleNativeChoiceMenuFor(
            ulong ownerSteamId,
            CharacterActorContext actor)
        {
            MultiAnswerGUI menu = GetCurrentMultiAnswer();
            return menu != null && menu.gameObject.activeInHierarchy &&
                   !IsRemoteAnswerPresentation(menu) &&
                   IsCurrentChoiceMenuSnapshotLive(menu) &&
                   retainedNativeChoiceMenu.IsSceneFor(
                       ownerSteamId,
                       actor);
        }


        /// <summary>
        /// Also patch MultiAnswerGUI to show at the correct player position
        /// </summary>
        [HarmonyPatch(typeof(MultiAnswerGUI), "ShowAnswers",
            new System.Type[] { typeof(List<AnswerVisualData>), typeof(Transform), typeof(MultiAnswerGUI.MultiAnswerResult), typeof(bool), typeof(GJCommons.VoidDelegate), typeof(WorldGameObject) })]
        [HarmonyPrefix]
        public static bool MultiAnswerGUI_ShowAnswers_Prefix(
            List<AnswerVisualData> answers,
            ref Transform link,
            bool show_to_left,
            out MultiAnswerPresentationState __state)
        {
            __state = new MultiAnswerPresentationState();
            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return true;

            if (applyingRemoteAnswerPresentation)
                return true;

            DialogueBranchSyncPatches.Reset();

            // A replacement ShowAnswers call starts a new local menu lifetime.
            // Never leave the preceding menu authorized while the replacement is
            // being constructed.
            InvalidateCurrentChoiceMenuOwnership(false);
            lineSpeakerChoiceMenu = null;
            lineSpeakerChooser = CSteamID.Nil;
            bool hasCost = HasCostOrReward(answers);
            currentMenuHasCost = hasCost;

            var dialogueSync = DialogueSync.Instance;
            if (dialogueSync == null)
                return true;

            localAnswerHoverIndex = -1;
            if (NpcInteractionSyncPatches.HasLocalNpcVisualAuthority() ||
                (dialogueSync.IsInSyncedDialogue &&
                 dialogueSync.LocalPlayerLastAdvanced))
            {
                __state.MenuGeneration =
                    dialogueSync.NotifyDialogueOptions(
                        answers,
                        show_to_left,
                        out bool requireGeneratedLifetime,
                        out List<string> generatedAnswerIds,
                        out CharacterActorContext generatedOwnerActor);
                __state.RequireGeneratedLifetime =
                    requireGeneratedLifetime;
                __state.ExpectedAnswerIds = generatedAnswerIds;
                if (requireGeneratedLifetime)
                {
                    __state.MenuOwnerSteamId =
                        SteamUser.GetSteamID().m_SteamID;
                    __state.MenuOwnerActor = generatedOwnerActor;
                }
                __state.RegisterAdmittedRemoteActors =
                    __state.MenuGeneration != 0UL;
            }

            // A participant advanced the last line of this player's dialogue: the
            // menu is shown above that participant, who answers it. A menu with a
            // price or a reward stays with this player.
            if (__state.MenuGeneration != 0UL && !hasCost &&
                dialogueSync.IsLocallyOwnedDialogue &&
                dialogueSync.TryGetParticipantLineSpeaker(out CSteamID chooser) &&
                onlineCoop.IsRemotePlayer(chooser) &&
                TryGetPlayerDialogueAnchor(onlineCoop, chooser, out Transform chooserAnchor))
            {
                link = chooserAnchor;
                __state.LineSpeakerChooser = chooser;
                CoopMod.Logger.LogInfo(
                    "[OnlineDialogue] Routed multi-answer to " +
                    SteamFriends.GetFriendPersonaName(chooser) + ", who answers it");
                return true;
            }

            if (!dialogueSync.IsInSyncedDialogue ||
                dialogueSync.LastDialogueAdvancer == CSteamID.Nil)
            {
                return true;
            }

            CharacterActorScope actorScope = null;
            if (!dialogueSync.LocalPlayerLastAdvanced &&
                !dialogueSync.TryEnterRemoteDialoguePresentationActor(
                    dialogueSync.LastDialogueAdvancer,
                    out actorScope))
            {
                return false;
            }
            __state.ActorScope = actorScope;
            if (!dialogueSync.LocalPlayerLastAdvanced &&
                dialogueSync.TryGetRemoteDialogueActorContext(
                    dialogueSync.LastDialogueAdvancer,
                    out CharacterActorContext remoteChoiceActor))
            {
                __state.RemoteChoiceSender =
                    dialogueSync.LastDialogueAdvancer;
                __state.RemoteChoiceActor = remoteChoiceActor;
                __state.MenuOwnerSteamId =
                    __state.RemoteChoiceSender.m_SteamID;
                __state.MenuOwnerActor = remoteChoiceActor;
                if (dialogueSync.TryGetRemoteDialogueMenuGrant(
                        __state.RemoteChoiceSender,
                        remoteChoiceActor,
                        out ulong remoteMenuGeneration,
                        out List<string> remoteAnswerIds))
                {
                    __state.MenuGeneration = remoteMenuGeneration;
                    __state.ExpectedAnswerIds = remoteAnswerIds;
                    __state.RegisterAdmittedRemoteActors = true;
                }
            }

            WorldGameObject owner = dialogueSync.LocalPlayerLastAdvanced
                ? MainGame.me?.player
                : onlineCoop.GetRemotePlayer(dialogueSync.LastDialogueAdvancer);
            CSteamID ownerSteamID = dialogueSync.LocalPlayerLastAdvanced
                ? SteamUser.GetSteamID()
                : dialogueSync.LastDialogueAdvancer;
            if (!onlineCoop.TryGetRedEyeIntroDialogueAnchor(
                    ownerSteamID,
                    out Transform dialogueAnchor))
            {
                dialogueAnchor = owner?.bubble_pos_tf;
            }
            // This player's copy of the owner's menu, which this player answers.
            if (!hasCost && dialogueSync.IsLocalAnswerChooser &&
                TryGetPlayerDialogueAnchor(onlineCoop, SteamUser.GetSteamID(), out Transform localAnchor))
            {
                dialogueAnchor = localAnchor;
            }
            if (dialogueAnchor != null)
            {
                link = dialogueAnchor;
                CoopMod.Logger.LogInfo(
                    dialogueSync.LocalPlayerLastAdvanced
                        ? "[OnlineDialogue] Routed multi-answer to local dialogue advancer"
                        : "[OnlineDialogue] Routed multi-answer to remote dialogue advancer");
            }
            return true;
        }

        [HarmonyPatch(typeof(MultiAnswerGUI), "ShowAnswers",
            new System.Type[] { typeof(List<AnswerVisualData>), typeof(Transform), typeof(MultiAnswerGUI.MultiAnswerResult), typeof(bool), typeof(GJCommons.VoidDelegate), typeof(WorldGameObject) })]
        [HarmonyPostfix]
        public static void MultiAnswerGUI_ShowAnswers_Postfix(
            MultiAnswerPresentationState __state)
        {
            if (__state == null || applyingRemoteAnswerPresentation)
                return;

            MultiAnswerGUI menu = GetCurrentMultiAnswer();
            if (menu == null || !menu.gameObject.activeInHierarchy ||
                IsRemoteAnswerPresentation(menu))
            {
                return;
            }

            try
            {
                RegisterRemoteChoiceMenuOwnership(menu, __state);
                if (__state.LineSpeakerChooser != CSteamID.Nil &&
                    object.ReferenceEquals(remoteChoiceMenu, menu) &&
                    remoteChoiceMenuGeneration != 0UL &&
                    remoteChoiceMenuOwnerSteamId == SteamUser.GetSteamID().m_SteamID)
                {
                    lineSpeakerChoiceMenu = menu;
                    lineSpeakerChooser = __state.LineSpeakerChooser;
                }
            }
            catch (System.Exception ex)
            {
                BlockChoiceMenuAndClearOwnership(menu);
                LogRemoteChoiceRejection(
                    "menu registration failed: " + ex.Message);
            }
        }

        [HarmonyPatch(typeof(MultiAnswerGUI), "ShowAnswers",
            new System.Type[] { typeof(List<AnswerVisualData>), typeof(Transform), typeof(MultiAnswerGUI.MultiAnswerResult), typeof(bool), typeof(GJCommons.VoidDelegate), typeof(WorldGameObject) })]
        [HarmonyFinalizer]
        public static System.Exception MultiAnswerGUI_ShowAnswers_Finalizer(
            System.Exception __exception,
            MultiAnswerPresentationState __state)
        {
            __state?.ActorScope?.Dispose();
            return __exception;
        }

        internal static MultiAnswerGUI GetCurrentMultiAnswer()
        {
            return CurrentAnswerGuiField?.GetValue(null) as MultiAnswerGUI;
        }

        internal static bool IsRemoteAnswerPresentation(
            MultiAnswerGUI gui)
        {
            return gui != null &&
                   remoteAnswerPresentation != null &&
                   gui == remoteAnswerPresentation;
        }

        internal static bool IsRemoteAnswerPresentationFor(
            CSteamID senderID,
            CharacterActorContext actor,
            ulong menuGeneration)
        {
            return senderID != CSteamID.Nil && actor != null &&
                   actor.SteamId == senderID.m_SteamID &&
                   remoteAnswerPresentation != null &&
                   remoteAnswerLifetime.IsCurrent(
                       senderID.m_SteamID,
                       actor,
                       menuGeneration,
                       remoteAnswerPresentation) &&
                   remoteAnswerSender == senderID &&
                   remoteAnswerMenuOwnerSteamId == senderID.m_SteamID &&
                   remoteAnswerGeneration == menuGeneration &&
                   IsSameActorBinding(remoteAnswerActor, actor) &&
                   object.ReferenceEquals(
                       GetCurrentMultiAnswer(),
                       remoteAnswerPresentation) &&
                   remoteAnswerPresentation.gameObject.activeInHierarchy;
        }

        internal static bool TryApplyRemoteOwnedChoice(
            CSteamID senderID,
            CharacterActorContext actor,
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText)
        {
            MultiAnswerGUI menu;
            CharacterActorScope scope;
            try
            {
                if (senderID == CSteamID.Nil ||
                    menuOwnerSteamId == 0UL ||
                    senderID.m_SteamID != menuOwnerSteamId ||
                    actor == null || actor.SteamId != menuOwnerSteamId ||
                    !TryResolveOwnedChoice(
                        senderID,
                        actor,
                        menuOwnerSteamId,
                        menuGeneration,
                        choiceIndex,
                        choiceText,
                        out menu,
                        out scope))
                {
                    return false;
                }
            }
            catch (System.Exception ex)
            {
                LogRemoteChoiceRejection(
                    "owned menu validation failed: " + ex.Message);
                return false;
            }

            // Consume the complete menu grant before invoking game code. If the
            // callback throws after a partial mutation, a retry must not execute it
            // again against the same menu.
            ConsumeRemoteChoiceMenuOwnership();
            using (scope)
            {
                try
                {
                    using (BeginRemoteChoiceApplication())
                        menu.OnChosen(choiceText);
                    return true;
                }
                catch (System.Exception ex)
                {
                    LogRemoteChoiceRejection(
                        "owned menu callback threw: " + ex.Message);
                    return true;
                }
            }
        }

        internal static bool RetireRemoteChoiceMenuExactLifetime(
            ulong menuOwnerSteamId,
            CharacterActorContext exactOwnerActor,
            ulong menuGeneration)
        {
            if (!retainedNativeChoiceMenu.TryRetireExact(
                    menuOwnerSteamId,
                    exactOwnerActor,
                    menuGeneration,
                    out RetainedDialogueNativeMenuPolicy.Lifetime retired))
            {
                return false;
            }

            MultiAnswerGUI retiredMenu = retired.Menu as MultiAnswerGUI;
            remoteChoiceMenuActors.Clear();
            remoteChoiceMenuOptions.Clear();
            if (retiredMenu != null && retiredMenu.gameObject.activeInHierarchy)
                blockedRemoteChoiceMenu = retiredMenu;
            else if (object.ReferenceEquals(blockedRemoteChoiceMenu, retiredMenu))
                blockedRemoteChoiceMenu = null;
            return true;
        }

        internal static bool RetireRemoteChoiceMenuExactOwner(
            ulong menuOwnerSteamId,
            CharacterActorContext exactOwnerActor)
        {
            if (!retainedNativeChoiceMenu.TryRetireExactOwner(
                    menuOwnerSteamId,
                    exactOwnerActor,
                    out RetainedDialogueNativeMenuPolicy.Lifetime retired))
            {
                return false;
            }

            MultiAnswerGUI retiredMenu = retired.Menu as MultiAnswerGUI;
            remoteChoiceMenuActors.Clear();
            remoteChoiceMenuOptions.Clear();
            if (retiredMenu != null && retiredMenu.gameObject.activeInHierarchy)
                blockedRemoteChoiceMenu = retiredMenu;
            else if (object.ReferenceEquals(blockedRemoteChoiceMenu, retiredMenu))
                blockedRemoteChoiceMenu = null;
            return true;
        }

        internal static bool TryCloseRemoteAnswerPresentation(
            CSteamID senderID,
            CharacterActorContext actor,
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int selectedIndex,
            string choiceText)
        {
            try
            {
                if (remoteAnswerPresentation == null ||
                    menuOwnerSteamId == 0UL ||
                    senderID == CSteamID.Nil ||
                    senderID.m_SteamID != menuOwnerSteamId ||
                    actor == null || actor.SteamId != menuOwnerSteamId ||
                    remoteAnswerMenuOwnerSteamId != menuOwnerSteamId ||
                    !IsActorAdmissionCurrent(
                        remoteAnswerActor,
                        menuOwnerSteamId) ||
                    menuGeneration == 0UL ||
                    remoteAnswerGeneration != menuGeneration ||
                    !remoteAnswerChoiceActors.TryGetValue(
                        senderID.m_SteamID,
                        out CharacterActorContext admittedActor) ||
                    !IsSameActorBinding(admittedActor, actor) ||
                    !object.ReferenceEquals(
                        GetCurrentMultiAnswer(),
                        remoteAnswerPresentation) ||
                    !TryValidateAnswer(
                        remoteAnswerPresentation,
                        selectedIndex,
                        choiceText,
                        remoteAnswerOptions,
                        remoteAnswerIds,
                        out MultiAnswerOptionGUI _))
                {
                    return false;
                }
            }
            catch (System.Exception ex)
            {
                LogRemoteChoiceRejection(
                    "read-only menu validation failed: " + ex.Message);
                return false;
            }

            if (!TryEnterRemoteAnswerActor(
                    senderID,
                    actor,
                    out CharacterActorScope scope,
                    out CharacterHandleFailure failure))
            {
                LogRemoteChoiceRejection(
                    "read-only menu actor binding " + failure);
                return false;
            }

            using (scope)
            {
                if (!retainedNativeChoiceMenu
                        .TryRetireReadOnlyAnswerForCurrentAdmission(
                            menuOwnerSteamId,
                            actor,
                            menuGeneration,
                            remoteAnswerPresentation,
                            out CharacterActorContext canonicalActor,
                            out RemoteDialoguePresentationLease retiredLease))
                {
                    return false;
                }
                if (!object.ReferenceEquals(
                        canonicalActor,
                        remoteAnswerActor))
                {
                    return false;
                }

                return CloseRemoteAnswerPresentation(
                    retiredLease,
                    selectedIndex);
            }
        }

        public static void ShowRemoteAnswerPresentation(
            CSteamID senderID,
            CharacterActorContext actor,
            ulong menuGeneration,
            List<AnswerVisualData> answers,
            bool showToLeft)
        {
            if (senderID == CSteamID.Nil ||
                actor == null ||
                actor.SteamId != senderID.m_SteamID ||
                menuGeneration == 0UL ||
                menuGeneration >
                    SteamP2PManager.MaximumDialogueMenuGeneration ||
                answers == null ||
                answers.Count == 0)
            {
                return;
            }

            if (!TryEnterRemoteAnswerActor(
                    senderID,
                    actor,
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure failure))
            {
                CoopMod.Logger.LogWarning(
                    $"[OnlineDialogue] Rejected remote answer presentation: actor binding {failure}");
                return;
            }

            using (actorScope)
            {

            MultiAnswerGUI current = GetCurrentMultiAnswer();
            if (current != null &&
                current.gameObject.activeInHierarchy &&
                !IsRemoteAnswerPresentation(current))
            {
                if (TryBindRemoteGenerationToExistingMenu(
                        current,
                        senderID,
                        actor,
                        menuGeneration,
                        answers))
                {
                    return;
                }
                // The authenticated Options packet installed a newer global
                // lifetime. If it cannot bind to this exact GUI instance, the
                // old GUI must lose authorization before it remains on screen.
                InvalidateCurrentChoiceMenuOwnership(true);
                LogRemoteChoiceRejection(
                    "competing options did not bind the current menu");
                return;
            }

            CloseAnyRemoteAnswerPresentation();

            WorldGameObject remotePlayer =
                OnlineCoopManager.Instance?.GetRemotePlayer(senderID);
            Transform remoteDialogueAnchor = null;
            OnlineCoopManager.Instance?.TryGetRedEyeIntroDialogueAnchor(
                senderID,
                out remoteDialogueAnchor);
            if (remoteDialogueAnchor == null)
                remoteDialogueAnchor = remotePlayer?.bubble_pos_tf;
            if (NpcInteractionSyncPatches.IsRemoteNpcInteractionDeferred(senderID))
            {
                // A distant speaker may be in another subscene or outside the
                // camera. Anchor the read-only copy locally, but retain the remote
                // talker and exact menu/actor grant below. This grants no input.
                remoteDialogueAnchor = MainGame.me?.player?.bubble_pos_tf ??
                    remoteDialogueAnchor;
            }
            remoteAnswerHasCost = HasCostOrReward(answers);
            // A participant advanced the owner's last line, so that participant
            // (this player or another) answers this menu, shown above it.
            CSteamID answerer = CSteamID.Nil;
            if (!remoteAnswerHasCost &&
                DialogueSync.Instance?.TryGetAnswererFor(senderID.m_SteamID, out answerer) == true &&
                TryGetPlayerDialogueAnchor(OnlineCoopManager.Instance, answerer,
                    out Transform answererAnchor))
            {
                remoteDialogueAnchor = answererAnchor;
            }
            if (remotePlayer == null || remoteDialogueAnchor == null)
            {
                CoopMod.Logger.LogWarning(
                    "[OnlineDialogue] Could not show remote answer menu because its player anchor is unavailable");
                return;
            }

            bool previousPresentationState =
                applyingRemoteAnswerPresentation;
            applyingRemoteAnswerPresentation = true;
            try
            {
                MultiAnswerGUI.ShowAnswers(
                    answers,
                    remoteDialogueAnchor,
                    chosen => { },
                    showToLeft,
                    null,
                    remotePlayer);
                remoteAnswerPresentation = GetCurrentMultiAnswer();
                remoteAnswerHoverIndex = -1;

                if (remoteAnswerPresentation != null &&
                    TrySnapshotAnswers(
                        remoteAnswerPresentation,
                        remoteAnswerOptions,
                        remoteAnswerIds))
                {
                    if (remoteAnswerLifetime.Publish(
                            senderID.m_SteamID,
                            actor,
                            menuGeneration,
                            remoteAnswerPresentation) == null)
                    {
                        CloseAnyRemoteAnswerPresentation();
                        return;
                    }
                    remoteAnswerSender = senderID;
                    remoteAnswerActor = actor;
                    remoteAnswerMenuOwnerSteamId = senderID.m_SteamID;
                    remoteAnswerGeneration = menuGeneration;
                    CaptureAdmittedRemoteChoiceActors(
                        remoteAnswerChoiceActors,
                        senderID,
                        actor);
                    CoopMod.Logger.LogInfo(
                        $"[OnlineDialogue] Showing {answers.Count} " +
                        (IsLocalPresentationChooser() ? "dialogue options to answer for " : "read-only dialogue options from ") +
                        SteamFriends.GetFriendPersonaName(senderID) +
                        $" (menu={menuGeneration})");
                }
                else
                {
                    remoteAnswerSender = CSteamID.Nil;
                    remoteAnswerActor = null;
                    remoteAnswerMenuOwnerSteamId = 0UL;
                    remoteAnswerGeneration = 0UL;
                    remoteAnswerChoiceActors.Clear();
                    remoteAnswerOptions.Clear();
                    remoteAnswerIds.Clear();
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[OnlineDialogue] Failed to show remote answer menu: " +
                    ex.Message);
                CloseAnyRemoteAnswerPresentation();
            }
            finally
            {
                applyingRemoteAnswerPresentation =
                    previousPresentationState;
            }
            }
        }

        public static void ApplyRemoteAnswerHover(
            CSteamID senderID,
            int choiceIndex)
        {
            if (remoteAnswerPresentation == null ||
                remoteAnswerSender != senderID ||
                AnswersField == null)
            {
                return;
            }

            if (HasDifferentCurrentActor(remoteAnswerActor))
                return;

            if (!TryEnterRemoteAnswerActor(
                    senderID,
                    remoteAnswerActor,
                    out CharacterActorScope scope,
                    out CharacterHandleFailure failure))
            {
                CoopMod.Logger.LogWarning(
                    $"[OnlineDialogue] Closed stale remote answer presentation: actor binding {failure}");
                CloseRemoteAnswerPresentation(senderID, -1);
                return;
            }

            using (scope)
            {
                ApplyRemoteAnswerHoverBound(choiceIndex);
            }
        }

        public static bool CloseRemoteAnswerPresentation(
            CSteamID senderID,
            int selectedIndex)
        {
            RemoteDialoguePresentationLease lease =
                remoteAnswerLifetime.Current;
            if (remoteAnswerPresentation == null ||
                (senderID != CSteamID.Nil &&
                 remoteAnswerSender != senderID) ||
                lease == null ||
                !remoteAnswerLifetime.TryRetire(lease))
            {
                return false;
            }

            return CloseRemoteAnswerPresentation(lease, selectedIndex);
        }

        private static bool CloseRemoteAnswerPresentation(
            RemoteDialoguePresentationLease lease,
            int selectedIndex)
        {
            CharacterActorContext leaseActor =
                lease?.Actor as CharacterActorContext;
            if (lease == null || remoteAnswerPresentation == null ||
                leaseActor == null ||
                !object.ReferenceEquals(
                    remoteAnswerPresentation,
                    lease.NativePresentation) ||
                remoteAnswerSender.m_SteamID != lease.OwnerSteamId ||
                remoteAnswerMenuOwnerSteamId != lease.OwnerSteamId ||
                remoteAnswerGeneration != lease.Generation ||
                !object.ReferenceEquals(remoteAnswerActor, leaseActor))
            {
                return false;
            }

            if (selectedIndex >= 0 &&
                TryEnterRemoteAnswerActor(
                    new CSteamID(lease.OwnerSteamId),
                    leaseActor,
                    out CharacterActorScope scope,
                    out CharacterHandleFailure _))
            {
                using (scope)
                    ApplyRemoteAnswerHoverBound(selectedIndex);
            }

            // Hover updates and actor-scope entry are callback boundaries. A
            // successor may have been published while they ran; never clear or
            // hide that successor on behalf of this retired lease.
            if (!object.ReferenceEquals(
                    remoteAnswerPresentation,
                    lease.NativePresentation) ||
                remoteAnswerSender.m_SteamID != lease.OwnerSteamId ||
                remoteAnswerGeneration != lease.Generation ||
                !object.ReferenceEquals(remoteAnswerActor, leaseActor))
            {
                return false;
            }

            string senderName =
                lease.OwnerSteamId == 0UL
                    ? "remote player"
                    : SteamFriends.GetFriendPersonaName(
                        new CSteamID(lease.OwnerSteamId));
            MultiAnswerGUI presentationToClose =
                lease.NativePresentation as MultiAnswerGUI;
            remoteAnswerPresentation = null;
            remoteAnswerSender = CSteamID.Nil;
            remoteAnswerActor = null;
            remoteAnswerMenuOwnerSteamId = 0UL;
            remoteAnswerGeneration = 0UL;
            remoteAnswerChoiceActors.Clear();
            remoteAnswerOptions.Clear();
            remoteAnswerIds.Clear();
            remoteAnswerHoverIndex = -1;
            bool previousPresentationState =
                applyingRemoteAnswerPresentation;
            applyingRemoteAnswerPresentation = true;
            try
            {
                if (object.ReferenceEquals(
                        GetCurrentMultiAnswer(),
                        presentationToClose))
                {
                    MultiAnswerGUI.HideAnyctive();
                }
            }
            catch (System.Exception ex)
            {
                LogRemoteChoiceRejection(
                    "answer presentation close failed: " + ex.Message);
            }
            finally
            {
                applyingRemoteAnswerPresentation =
                    previousPresentationState;
            }
            CoopMod.Logger.LogInfo(
                $"[OnlineDialogue] Closed read-only dialogue options from {senderName}");
            return true;
        }

        /// <summary>
        /// Close only the exact owner admission and menu lifetime retained by a
        /// caller. A cleanup from an earlier menu cannot dismiss its successor.
        /// </summary>
        internal static bool CloseRemoteAnswerPresentation(
            CSteamID senderID,
            CharacterActorContext actor,
            ulong menuGeneration)
        {
            return CloseExactRemoteAnswerPresentation(
                senderID,
                actor,
                menuGeneration,
                -1);
        }

        private static bool CloseExactRemoteAnswerPresentation(
            CSteamID senderID,
            CharacterActorContext actor,
            ulong menuGeneration,
            int selectedIndex)
        {
            if (senderID == CSteamID.Nil || actor == null ||
                actor.SteamId != senderID.m_SteamID ||
                menuGeneration == 0UL ||
                remoteAnswerPresentation == null ||
                !remoteAnswerLifetime.IsCurrent(
                    senderID.m_SteamID,
                    actor,
                    menuGeneration,
                    remoteAnswerPresentation) ||
                remoteAnswerSender != senderID ||
                remoteAnswerMenuOwnerSteamId != senderID.m_SteamID ||
                remoteAnswerGeneration != menuGeneration ||
                !object.ReferenceEquals(remoteAnswerActor, actor))
            {
                return false;
            }

            RemoteDialoguePresentationLease lease =
                remoteAnswerLifetime.Current;
            if (!remoteAnswerLifetime.TryRetire(lease))
                return false;
            return CloseRemoteAnswerPresentation(lease, selectedIndex);
        }

        public static void CloseAnyRemoteAnswerPresentation()
        {
            CloseRemoteAnswerPresentation(CSteamID.Nil, -1);
        }

        internal static void ResetRemoteDialogueState()
        {
            DialogueBranchSyncPatches.Reset();
            CloseAnyRemoteAnswerPresentation();
            // A remote-owned (including generation-zero candidate) menu must not
            // become an ordinary vanilla menu merely because the session is being
            // torn down. Preserve that live instance as a tombstone until Hide or
            // the next ShowAnswers replaces it. Only a fully-bound local menu may
            // safely return to vanilla ownership.
            InvalidateCurrentChoiceMenuOwnership(
                preserveExactLocalMenu: true);
            ClearRemoteChoiceMenuOwnership();
            remoteAnswerPresentation = null;
            remoteAnswerLifetime.Reset();
            remoteAnswerSender = CSteamID.Nil;
            remoteAnswerActor = null;
            remoteAnswerMenuOwnerSteamId = 0UL;
            remoteAnswerGeneration = 0UL;
            remoteAnswerChoiceActors.Clear();
            remoteAnswerOptions.Clear();
            remoteAnswerIds.Clear();
            remoteAnswerHoverIndex = -1;
            localAnswerHoverIndex = -1;
            lineSpeakerChoiceMenu = null;
            lineSpeakerChooser = CSteamID.Nil;
            bubblesNotDisappearingBefore.Clear();
            bubblesWithAdvanceInputBefore.Clear();
            remotelySynchronizedBubbles.Clear();
            remoteChoiceDiagnosticCount = 0;
            ClearLocallyClaimedRemoteChoice();
        }

        internal static void PruneStaleRemoteAnswerPresentation()
        {
            PruneStaleRemoteChoiceMenu();
            if (remoteAnswerPresentation == null)
            {
                remoteAnswerPresentation = null;
                remoteAnswerSender = CSteamID.Nil;
                remoteAnswerActor = null;
                remoteAnswerMenuOwnerSteamId = 0UL;
                remoteAnswerGeneration = 0UL;
                remoteAnswerChoiceActors.Clear();
                remoteAnswerOptions.Clear();
                remoteAnswerIds.Clear();
                remoteAnswerHoverIndex = -1;
                return;
            }

            if (HasDifferentCurrentActor(remoteAnswerActor))
                return;

            if (!TryEnterRemoteAnswerActor(
                    remoteAnswerSender,
                    remoteAnswerActor,
                    out CharacterActorScope scope,
                    out CharacterHandleFailure failure))
            {
                CoopMod.Logger.LogWarning(
                    $"[OnlineDialogue] Closed remote answer presentation after actor lifecycle change: {failure}");
                CloseRemoteAnswerPresentation(remoteAnswerSender, -1);
                return;
            }

            scope.Dispose();
        }

        private static void PruneStaleRemoteChoiceMenu()
        {
            if (remoteChoiceMenu == null)
                return;
            if (!IsCurrentChoiceMenuSnapshotLive(remoteChoiceMenu))
            {
                InvalidateCurrentChoiceMenuOwnership(false);
                return;
            }

            ulong localSteamId = SteamUser.GetSteamID().m_SteamID;
            if (remoteChoiceMenuOwnerSteamId == localSteamId)
                return;
            if (remoteChoiceMenuOwnerSteamId == 0UL ||
                !remoteChoiceMenuActors.TryGetValue(
                    remoteChoiceMenuOwnerSteamId,
                    out CharacterActorContext ownerActor))
            {
                InvalidateCurrentChoiceMenuOwnership(false);
                return;
            }
            if (HasDifferentCurrentActor(ownerActor))
                return;
            if (!TryEnterRemoteAnswerActor(
                    new CSteamID(remoteChoiceMenuOwnerSteamId),
                    ownerActor,
                    out CharacterActorScope scope,
                    out CharacterHandleFailure _))
            {
                InvalidateCurrentChoiceMenuOwnership(false);
                return;
            }
            scope.Dispose();
        }

        [HarmonyPatch(typeof(MultiAnswerGUI), "Update")]
        [HarmonyPrefix]
        public static bool MultiAnswerGUI_Update_InputGuard(
            MultiAnswerGUI __instance)
        {
            if (IsRemoteAnswerPresentation(__instance))
                PruneStaleRemoteAnswerPresentation();
            // The player who answers the owner's menu navigates it here.
            return !IsRemoteAnswerPresentation(__instance) ||
                IsLocalPresentationChooser();
        }

        [HarmonyPatch(typeof(MultiAnswerOptionGUI), nameof(MultiAnswerOptionGUI.OnChosen))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool MultiAnswerOptionGUI_OnChosen_InputGuard(
            MultiAnswerOptionGUI __instance,
            out LocalChoiceExecutionState __state)
        {
            __state = null;
            if (applyingRemoteDialogueChoiceDepth > 0)
                return true;
            activePaidChoice = null;
            if (!IsRemoteAnswerOption(__instance))
            {
                MultiAnswerGUI shown = GetCurrentMultiAnswer();
                if (IsAnsweredByRemoteChooser(shown))
                {
                    LazyInput.ClearAllKeysDown();
                    LogRemoteChoiceRejection(
                        "this menu is answered by the player the last line was advanced by");
                    return false;
                }
                // This player's cutscene copy of a menu this player answers: the
                // owner applies the answer and every copy follows it.
                if (TryForwardCopyChoice(__instance, shown))
                {
                    LazyInput.ClearAllKeysDown();
                    return false;
                }
                if (ShouldBlockCurrentChoiceMenuInput())
                    return false;

                MultiAnswerGUI menu = GetCurrentMultiAnswer();
                if (!TryGetCurrentMenuLifetime(
                        menu,
                        out ulong menuOwnerSteamId,
                        out ulong menuGeneration))
                {
                    return !ShouldBlockCurrentChoiceMenuInput();
                }

                if (!TryReadChoiceEligibility(
                        __instance,
                        out bool choiceEligible))
                {
                    LogRemoteChoiceRejection(
                        "option-level input eligibility could not be " +
                        "validated");
                    return false;
                }
                if (!choiceEligible)
                {
                    // Match vanilla's initial no-op gates without consuming the
                    // synchronized menu claim. The same option can be retried once
                    // its animation/lock state becomes pickable.
                    return true;
                }

                int choiceIndex = -1;
                string choiceText = null;
                for (int i = 0; i < remoteChoiceMenuOptions.Count; i++)
                {
                    if (!object.ReferenceEquals(
                            remoteChoiceMenuOptions[i],
                            __instance))
                    {
                        continue;
                    }
                    choiceIndex = i;
                    choiceText = remoteChoiceMenuAnswerIds[i];
                    break;
                }
                bool remoteOwned = menuOwnerSteamId !=
                    SteamUser.GetSteamID().m_SteamID;
                // Only the menu owner pays for an answer on its own menu, and the price must be readable before the
                // native option debits: anything else stops here, before a claim is sent and before a coin is taken.
                DialoguePaidChoiceClick click = DialoguePaidChoicePolicy.DecideClick(
                    ReadPaidChoicePrice(__instance, out string priceDigest),
                    remoteOwned);
                if (click == DialoguePaidChoiceClick.Stop)
                {
                    LogRemoteChoiceRejection(
                        "the price of the chosen answer could not be read, or a paid answer was clicked on a " +
                        "remote-owned menu");
                    return false;
                }
                CharacterActorContext chooserActor = null;
                CharacterActorScope chooserScope = null;
                if (choiceIndex < 0 || string.IsNullOrEmpty(choiceText) ||
                    !TryEnterLocalChoiceActor(
                        out chooserActor,
                        out chooserScope) ||
                    (remoteOwned &&
                     DialogueSync.Instance?.TryClaimLocalChoiceForRemoteMenu(
                         menuOwnerSteamId,
                         menuGeneration,
                         choiceIndex,
                         choiceText,
                         chooserActor) != true) ||
                    !IsActorAdmissionCurrent(
                        remoteChoiceMenuOwnerActor,
                        menuOwnerSteamId) ||
                    !IsActorAdmissionCurrent(
                        chooserActor,
                        SteamUser.GetSteamID().m_SteamID))
                {
                    chooserScope?.Dispose();
                    ClearLocallyClaimedRemoteChoice();
                    LogRemoteChoiceRejection(
                        "option-level local input could not claim the " +
                        "remote-owned menu");
                    return false;
                }

                // The receipt of a paid answer is filed before the claim is recorded and before the menu is consumed, so a
                // refused click leaves the menu as it was and takes nothing.
                DialoguePaidChoiceClaim paidChoice = null;
                if (!DialoguePaidChoicePolicy.ClickMayProceed(
                        click,
                        click == DialoguePaidChoiceClick.Reserve &&
                        TryReservePaidChoice(
                            menuOwnerSteamId,
                            menuGeneration,
                            choiceText,
                            priceDigest,
                            out paidChoice)))
                {
                    chooserScope?.Dispose();
                    ClearLocallyClaimedRemoteChoice();
                    return false;
                }

                locallyClaimedRemoteChoiceMenu = menu;
                locallyClaimedRemoteChoiceOwnerSteamId =
                    menuOwnerSteamId;
                locallyClaimedRemoteChoiceGeneration = menuGeneration;
                locallyClaimedRemoteChoiceIndex = choiceIndex;
                locallyClaimedRemoteChoiceText = choiceText;
                locallyClaimedRemoteChoiceOption = __instance;
                locallyClaimedRemoteChoiceOwnerActor =
                    remoteChoiceMenuOwnerActor;
                locallyClaimedRemoteChoiceChooserActor = chooserActor;
                ConsumeRemoteChoiceMenuOwnership();
                __state = new LocalChoiceExecutionState(chooserScope)
                {
                    PaidChoice = paidChoice
                };
                activePaidChoice = paidChoice;
                return true;
            }

            // The owner's menu, shown here: the player who answers it sends the
            // answer to the owner. The menu stays until the owner's answer arrives.
            if (IsLocalPresentationChooser())
                TryForwardPresentationChoice(__instance);
            LazyInput.ClearAllKeysDown();
            return false;
        }

        [HarmonyPatch(typeof(MultiAnswerOptionGUI), nameof(MultiAnswerOptionGUI.OnChosen))]
        [HarmonyPostfix]
        public static void MultiAnswerOptionGUI_OnChosen_ClaimPostfix(
            LocalChoiceExecutionState __state)
        {
            ClearLocallyClaimedRemoteChoice();
            __state?.Dispose();
        }

        [HarmonyPatch(typeof(MultiAnswerOptionGUI), nameof(MultiAnswerOptionGUI.OnChosen))]
        [HarmonyFinalizer]
        public static System.Exception MultiAnswerOptionGUI_OnChosen_ClaimFinalizer(
            System.Exception __exception,
            LocalChoiceExecutionState __state)
        {
            ClearLocallyClaimedRemoteChoice();
            SettlePaidChoice(__state, __exception != null);
            __state?.Dispose();
            return __exception;
        }

        [HarmonyPatch(typeof(MultiAnswerOptionGUI), nameof(MultiAnswerOptionGUI.OnFocused))]
        [HarmonyPrefix]
        public static bool MultiAnswerOptionGUI_OnFocused_Prefix(
            MultiAnswerOptionGUI __instance)
        {
            if (IsRemoteAnswerOption(__instance))
                return IsLocalPresentationChooser();
            if (IsAnsweredByRemoteChooser(GetCurrentMultiAnswer()))
                return false;

            NotifyLocalAnswerHover(__instance, true);
            return true;
        }

        [HarmonyPatch(typeof(MultiAnswerOptionGUI), nameof(MultiAnswerOptionGUI.OnUnfocused))]
        [HarmonyPrefix]
        public static bool MultiAnswerOptionGUI_OnUnfocused_Prefix(
            MultiAnswerOptionGUI __instance)
        {
            if (IsRemoteAnswerOption(__instance))
                return IsLocalPresentationChooser();
            if (IsAnsweredByRemoteChooser(GetCurrentMultiAnswer()))
                return false;

            NotifyLocalAnswerHover(__instance, false);
            return true;
        }

        [HarmonyPatch(typeof(UIButtonColor), "OnHover")]
        [HarmonyPrefix]
        public static bool UIButton_OnHover_AnswerMirrorPrefix(
            UIButtonColor __instance,
            bool isOver)
        {
            MultiAnswerOptionGUI option =
                __instance?.GetComponentInParent<MultiAnswerOptionGUI>();
            if (option == null)
                return true;
            if (IsRemoteAnswerOption(option))
                return IsLocalPresentationChooser();
            if (IsAnsweredByRemoteChooser(GetCurrentMultiAnswer()))
                return false;

            NotifyLocalAnswerHover(option, isOver);
            return true;
        }

        // ---- The player the last line was advanced by answers the next menu.

        private static bool HasCostOrReward(List<AnswerVisualData> answers)
        {
            if (answers == null)
                return false;
            foreach (AnswerVisualData answer in answers)
            {
                if (answer == null)
                    continue;
                if (!string.IsNullOrEmpty(answer.icon_price) ||
                    !string.IsNullOrEmpty(answer.price_txt) ||
                    answer.n_price != 0 ||
                    !string.IsNullOrEmpty(answer.icon_reward) ||
                    answer.n_reward != 0 ||
                    HasCostOrReward(answer.answer_visual_datas))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool TryGetPlayerDialogueAnchor(OnlineCoopManager onlineCoop,
            CSteamID player, out Transform anchor)
        {
            anchor = null;
            if (onlineCoop == null || player == CSteamID.Nil)
                return false;
            if (onlineCoop.TryGetRedEyeIntroDialogueAnchor(player, out anchor) && anchor != null)
                return true;
            WorldGameObject wgo = player == SteamUser.GetSteamID()
                ? MainGame.me?.player
                : onlineCoop.GetRemotePlayer(player);
            anchor = wgo?.bubble_pos_tf;
            return anchor != null;
        }

        /// <summary>
        /// This player's own menu is answered by another player, who is still in
        /// the game. When that player has left, this player answers it again.
        /// </summary>
        private static bool IsAnsweredByRemoteChooser(MultiAnswerGUI menu)
        {
            if (menu == null || lineSpeakerChoiceMenu == null ||
                !object.ReferenceEquals(menu, lineSpeakerChoiceMenu))
                return false;
            if (OnlineCoopManager.Instance?.IsRemotePlayer(lineSpeakerChooser) == true)
                return true;
            CoopMod.Logger.LogInfo(
                "[OnlineDialogue] The player who was to answer this menu left; the dialogue owner answers it");
            lineSpeakerChoiceMenu = null;
            lineSpeakerChooser = CSteamID.Nil;
            return false;
        }

        /// <summary>The owner's menu shown here is answered by this player.</summary>
        private static bool IsLocalPresentationChooser()
        {
            return remoteAnswerPresentation != null && !remoteAnswerHasCost &&
                DialogueSync.Instance?.IsLocalChooserFor(remoteAnswerMenuOwnerSteamId) == true;
        }

        private static void TryForwardPresentationChoice(MultiAnswerOptionGUI option)
        {
            int index = -1;
            for (int i = 0; i < remoteAnswerOptions.Count && i < remoteAnswerIds.Count; i++)
            {
                if (object.ReferenceEquals(remoteAnswerOptions[i], option))
                {
                    index = i;
                    break;
                }
            }
            if (index < 0)
                return;
            SendChoiceToMenuOwner(option, remoteAnswerMenuOwnerSteamId,
                remoteAnswerGeneration, index, remoteAnswerIds[index]);
        }

        private static bool TryForwardCopyChoice(MultiAnswerOptionGUI option, MultiAnswerGUI menu)
        {
            DialogueSync sync = DialogueSync.Instance;
            if (sync == null || menu == null || currentMenuHasCost ||
                !sync.IsLocalAnswerChooser ||
                !object.ReferenceEquals(menu, remoteChoiceMenu) ||
                !TryGetCurrentMenuLifetime(menu, out ulong owner, out ulong generation) ||
                owner == SteamUser.GetSteamID().m_SteamID ||
                !sync.IsLocalChooserFor(owner))
            {
                return false;
            }
            for (int i = 0; i < remoteChoiceMenuOptions.Count && i < remoteChoiceMenuAnswerIds.Count; i++)
            {
                if (!object.ReferenceEquals(remoteChoiceMenuOptions[i], option))
                    continue;
                SendChoiceToMenuOwner(option, owner, generation, i, remoteChoiceMenuAnswerIds[i]);
                return true;
            }
            return false;
        }

        private static void SendChoiceToMenuOwner(MultiAnswerOptionGUI option,
            ulong menuOwnerSteamId, ulong menuGeneration, int index, string answerId)
        {
            if (!TryReadChoiceEligibility(option, out bool eligible) || !eligible ||
                string.IsNullOrEmpty(answerId) || menuOwnerSteamId == 0UL || menuGeneration == 0UL)
                return;
            float now = Time.realtimeSinceStartup;
            if (now - lastForwardedChoiceAt < 0.4f)
                return;
            lastForwardedChoiceAt = now;
            CoopMod.Logger.LogInfo(
                $"[OnlineDialogue] Sent this player's answer {index} ({answerId}) to the dialogue owner");
            SteamP2PManager.Instance?.SendDialogueMessage(new CSteamID(menuOwnerSteamId),
                $"DLG_CHOICE:{menuOwnerSteamId}|{menuGeneration}|{index}|{answerId}");
        }

        /// <summary>
        /// The owner applies the answer of the player its menu is shown above, as
        /// if it clicked that answer itself, and broadcasts it like its own. True
        /// when the answer was for that menu from that player (applied, or refused
        /// with a log line); false leaves it to the other choice routes.
        /// </summary>
        internal static bool TryApplyLineSpeakerChoice(CSteamID senderID, string senderName,
            ulong menuOwnerSteamId, ulong menuGeneration, string answerId)
        {
            MultiAnswerGUI menu = GetCurrentMultiAnswer();
            if (senderID == CSteamID.Nil || senderID != lineSpeakerChooser ||
                menuOwnerSteamId != SteamUser.GetSteamID().m_SteamID ||
                !IsAnsweredByRemoteChooser(menu))
            {
                return false;
            }
            if (!TryGetCurrentMenuLifetime(menu, out ulong owner, out ulong generation) ||
                owner != menuOwnerSteamId || generation != menuGeneration)
            {
                CoopMod.Logger.LogInfo($"[OnlineDialogue] Ignored {senderName}'s answer for an older menu");
                return true;
            }
            int index = -1;
            for (int i = 0; i < remoteChoiceMenuAnswerIds.Count; i++)
            {
                if (!string.Equals(remoteChoiceMenuAnswerIds[i], answerId, System.StringComparison.Ordinal))
                    continue;
                if (index >= 0)
                {
                    CoopMod.Logger.LogWarning($"[OnlineDialogue] Ignored {senderName}'s answer: two answers share its id");
                    return true;
                }
                index = i;
            }
            if (index < 0 || index >= remoteChoiceMenuOptions.Count)
            {
                CoopMod.Logger.LogWarning($"[OnlineDialogue] Ignored {senderName}'s answer {answerId}: this menu does not offer it");
                return true;
            }
            MultiAnswerOptionGUI option = remoteChoiceMenuOptions[index];
            if (!TryReadChoiceEligibility(option, out bool eligible) || !eligible)
            {
                CoopMod.Logger.LogInfo($"[OnlineDialogue] Ignored {senderName}'s answer {answerId}: it cannot be picked yet");
                return true;
            }

            // Click the answer as this player: the native price, branch and
            // broadcast paths run exactly as for this player's own click.
            CSteamID chooser = lineSpeakerChooser;
            lineSpeakerChoiceMenu = null;
            lineSpeakerChooser = CSteamID.Nil;
            try
            {
                option.OnChosen();
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[OnlineDialogue] Could not apply {senderName}'s answer: {ex.Message}");
            }
            bool stillOpen = object.ReferenceEquals(remoteChoiceMenu, menu) &&
                remoteChoiceMenuGeneration == generation &&
                !object.ReferenceEquals(blockedRemoteChoiceMenu, menu);
            if (stillOpen)
            {
                // Refused on the way: the menu is still that player's to answer.
                lineSpeakerChoiceMenu = menu;
                lineSpeakerChooser = chooser;
                CoopMod.Logger.LogWarning($"[OnlineDialogue] {senderName}'s answer {answerId} was not applied");
            }
            else
            {
                CoopMod.Logger.LogInfo($"[OnlineDialogue] Applied {senderName}'s answer {index}: {answerId}");
            }
            return true;
        }

        private static bool IsRemoteAnswerOption(
            MultiAnswerOptionGUI option)
        {
            return option != null &&
                   remoteAnswerPresentation != null &&
                   option.GetComponentInParent<MultiAnswerGUI>() ==
                       remoteAnswerPresentation;
        }

        private static bool TryEnterRemoteAnswerActor(
            CSteamID senderID,
            CharacterActorContext actor,
            out CharacterActorScope scope,
            out CharacterHandleFailure failure)
        {
            scope = null;
            if (senderID == CSteamID.Nil ||
                actor == null ||
                actor.SteamId != senderID.m_SteamID)
            {
                failure = CharacterHandleFailure.InvalidHandle;
                return false;
            }

            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null ||
                !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(senderID))
            {
                failure = CharacterHandleFailure.NotAdmitted;
                return false;
            }

            return actor.TryEnter(out scope, out failure);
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

        private static void ApplyRemoteAnswerHoverBound(int choiceIndex)
        {
            if (remoteAnswerPresentation == null || AnswersField == null)
                return;

            try
            {
                var answers = AnswersField.GetValue(remoteAnswerPresentation)
                    as List<MultiAnswerOptionGUI>;
                if (answers == null)
                    return;

                int normalizedIndex =
                    choiceIndex >= 0 && choiceIndex < answers.Count
                        ? choiceIndex
                        : -1;
                if (normalizedIndex == remoteAnswerHoverIndex)
                    return;

                if (remoteAnswerHoverIndex >= 0 &&
                    remoteAnswerHoverIndex < answers.Count)
                {
                    SetAnswerFocused(
                        answers[remoteAnswerHoverIndex],
                        false);
                }

                remoteAnswerHoverIndex = normalizedIndex;
                if (remoteAnswerHoverIndex >= 0)
                    SetAnswerFocused(answers[remoteAnswerHoverIndex], true);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[OnlineDialogue] Failed to mirror remote answer hover: " +
                    ex.Message);
            }
        }

        private static void ReleaseRemoteAnswerPresentation(
            MultiAnswerGUI presentation)
        {
            if (!IsRemoteAnswerPresentation(presentation))
                return;

            if (!remoteAnswerLifetime.TryRetireNativePresentation(
                    presentation,
                    out RemoteDialoguePresentationLease retired) ||
                retired == null)
            {
                return;
            }

            remoteAnswerPresentation = null;
            remoteAnswerSender = CSteamID.Nil;
            remoteAnswerActor = null;
            remoteAnswerMenuOwnerSteamId = 0UL;
            remoteAnswerGeneration = 0UL;
            remoteAnswerChoiceActors.Clear();
            remoteAnswerOptions.Clear();
            remoteAnswerIds.Clear();
            remoteAnswerHoverIndex = -1;
            CoopMod.Logger.LogInfo(
                "[OnlineDialogue] Released closed remote answer presentation");
        }

        private static void RegisterRemoteChoiceMenuOwnership(
            MultiAnswerGUI menu,
            MultiAnswerPresentationState state)
        {
            ClearRemoteChoiceMenuOwnership();
            bool pendingRemoteLifetime =
                state != null && state.MenuGeneration == 0UL &&
                state.MenuOwnerSteamId != 0UL &&
                state.RemoteChoiceSender.m_SteamID ==
                    state.MenuOwnerSteamId &&
                state.RemoteChoiceActor != null &&
                state.RemoteChoiceActor.SteamId ==
                    state.MenuOwnerSteamId;
            if (state == null || state.MenuOwnerSteamId == 0UL)
            {
                if (state?.RequireGeneratedLifetime == true)
                    blockedRemoteChoiceMenu = menu;
                else
                    blockedRemoteChoiceMenu = null;
                if (state?.RequireGeneratedLifetime == true)
                {
                    LogRemoteChoiceRejection(
                        "required menu lifetime allocation failed");
                }
                return;
            }
            if (state.MenuOwnerActor == null ||
                state.MenuOwnerActor.SteamId != state.MenuOwnerSteamId ||
                !IsActorAdmissionCurrent(
                    state.MenuOwnerActor,
                    state.MenuOwnerSteamId))
            {
                blockedRemoteChoiceMenu = menu;
                LogRemoteChoiceRejection(
                    "menu owner admission was not current");
                return;
            }
            if ((!pendingRemoteLifetime && state.MenuGeneration == 0UL) ||
                state.MenuGeneration >
                    SteamP2PManager.MaximumDialogueMenuGeneration)
            {
                blockedRemoteChoiceMenu = menu;
                LogRemoteChoiceRejection(
                    "invalid generated menu lifetime");
                return;
            }
            var answerIds = new List<string>();
            if (!TrySnapshotAnswers(
                    menu,
                    remoteChoiceMenuOptions,
                    answerIds))
            {
                blockedRemoteChoiceMenu = menu;
                LogRemoteChoiceRejection(
                    "could not snapshot the shown answer menu");
                return;
            }
            if (state.MenuGeneration != 0UL &&
                !MatchesExpectedAnswerIds(
                    answerIds,
                    state.ExpectedAnswerIds))
            {
                blockedRemoteChoiceMenu = menu;
                remoteChoiceMenuOptions.Clear();
                LogRemoteChoiceRejection(
                    "shown menu differed from the advertised option list");
                return;
            }

            if (state.RemoteChoiceSender != CSteamID.Nil &&
                state.RemoteChoiceActor != null &&
                state.RemoteChoiceActor.SteamId ==
                    state.RemoteChoiceSender.m_SteamID)
            {
                remoteChoiceMenuActors[
                    state.RemoteChoiceSender.m_SteamID] =
                        state.RemoteChoiceActor;
            }

            if (state.RegisterAdmittedRemoteActors &&
                state.MenuGeneration != 0UL)
            {
                OnlineCoopManager online = OnlineCoopManager.Instance;
                List<KeyValuePair<CSteamID, PlayerComponent>> remotes =
                    online?.GetRemotePlayersSnapshot();
                if (remotes != null)
                {
                    for (int i = 0;
                         i < remotes.Count &&
                         remoteChoiceMenuActors.Count <
                             MaxRemoteChoiceOwners;
                         i++)
                    {
                        CSteamID senderID = remotes[i].Key;
                        if (senderID == CSteamID.Nil ||
                            online == null ||
                            !online.IsRemotePlayer(senderID) ||
                            !SteamIdCharacterResolver.TryResolve(
                                senderID,
                                out SteamIdCharacterHandle handle,
                                out CharacterHandleFailure _) ||
                            !SteamIdCharacterResolver
                                .TryCaptureActorContext(
                                    handle,
                                    out CharacterActorContext actor,
                                    out CharacterHandleFailure _))
                        {
                            continue;
                        }

                        remoteChoiceMenuActors[senderID.m_SteamID] =
                            actor;
                    }
                }
            }

            if (remoteChoiceMenuActors.Count == 0)
            {
                remoteChoiceMenuOptions.Clear();
                blockedRemoteChoiceMenu = null;
                return;
            }

            if (!retainedNativeChoiceMenu.Register(
                    menu,
                    state.MenuOwnerSteamId,
                    state.MenuOwnerActor,
                    state.MenuGeneration,
                    answerIds))
            {
                remoteChoiceMenuOptions.Clear();
                remoteChoiceMenuActors.Clear();
                blockedRemoteChoiceMenu = menu;
                LogRemoteChoiceRejection(
                    "native menu lifetime registration failed");
                return;
            }
            blockedRemoteChoiceMenu =
                state.MenuGeneration == 0UL ? menu : null;
        }

        private static bool TryBindRemoteGenerationToExistingMenu(
            MultiAnswerGUI menu,
            CSteamID ownerSender,
            CharacterActorContext ownerActor,
            ulong menuGeneration,
            List<AnswerVisualData> advertisedAnswers)
        {
            if (menu == null || advertisedAnswers == null ||
                ownerSender == CSteamID.Nil ||
                !IsActorAdmissionCurrent(
                    ownerActor,
                    ownerSender.m_SteamID) ||
                !remoteChoiceMenuActors.TryGetValue(
                    ownerSender.m_SteamID,
                    out CharacterActorContext pendingOwner) ||
                !IsCurrentChoiceMenuSnapshotLive(menu) ||
                !retainedNativeChoiceMenu.TryBindGeneration(
                    menu,
                    ownerSender.m_SteamID,
                    ownerActor,
                    pendingOwner,
                    menuGeneration,
                    ToAnswerIds(advertisedAnswers),
                    out CharacterActorContext canonicalOwnerActor))
            {
                return false;
            }
            if (object.ReferenceEquals(blockedRemoteChoiceMenu, menu))
                blockedRemoteChoiceMenu = null;
            CaptureAdmittedRemoteChoiceActors(
                remoteChoiceMenuActors,
                ownerSender,
                canonicalOwnerActor as CharacterActorContext);
            CoopMod.Logger.LogInfo(
                "[OnlineDialogue] Bound the existing exact menu to remote " +
                $"generation {menuGeneration}");
            return true;
        }

        private static void CaptureAdmittedRemoteChoiceActors(
            Dictionary<ulong, CharacterActorContext> target,
            CSteamID ownerSender,
            CharacterActorContext ownerActor)
        {
            target.Clear();
            if (ownerSender != CSteamID.Nil && ownerActor != null &&
                ownerActor.SteamId == ownerSender.m_SteamID)
            {
                target[ownerSender.m_SteamID] = ownerActor;
            }

            OnlineCoopManager online = OnlineCoopManager.Instance;
            List<KeyValuePair<CSteamID, PlayerComponent>> remotes =
                online?.GetRemotePlayersSnapshot();
            if (remotes == null)
                return;

            for (int i = 0;
                 i < remotes.Count && target.Count < MaxRemoteChoiceOwners;
                 i++)
            {
                CSteamID candidate = remotes[i].Key;
                if (candidate == CSteamID.Nil || online == null ||
                    !online.IsRemotePlayer(candidate) ||
                    !SteamIdCharacterResolver.TryResolve(
                        candidate,
                        out SteamIdCharacterHandle handle,
                        out CharacterHandleFailure _) ||
                    !SteamIdCharacterResolver.TryCaptureActorContext(
                        handle,
                        out CharacterActorContext actor,
                        out CharacterHandleFailure _))
                {
                    continue;
                }

                target[candidate.m_SteamID] = actor;
            }
        }

        private static bool TryGetCurrentMenuLifetime(
            MultiAnswerGUI menu,
            out ulong menuOwnerSteamId,
            out ulong menuGeneration)
        {
            menuOwnerSteamId = remoteChoiceMenuOwnerSteamId;
            menuGeneration = remoteChoiceMenuGeneration;
            if (menuOwnerSteamId == 0UL || menuGeneration == 0UL ||
                !IsActorAdmissionCurrent(
                    remoteChoiceMenuOwnerActor,
                    menuOwnerSteamId) ||
                !IsCurrentChoiceMenuSnapshotLive(menu))
            {
                if (remoteChoiceMenu != null)
                    InvalidateCurrentChoiceMenuOwnership(false);
                menuOwnerSteamId = 0UL;
                menuGeneration = 0UL;
                return false;
            }
            return true;
        }

        private static bool IsCurrentChoiceMenuSnapshotLive(
            MultiAnswerGUI menu)
        {
            if (menu == null || remoteChoiceMenu == null ||
                !retainedNativeChoiceMenu.IsCurrent(
                    menu,
                    remoteChoiceMenuOwnerSteamId,
                    remoteChoiceMenuOwnerActor,
                    remoteChoiceMenuGeneration) ||
                !object.ReferenceEquals(menu, remoteChoiceMenu) ||
                !object.ReferenceEquals(GetCurrentMultiAnswer(), menu) ||
                !menu.gameObject.activeInHierarchy || AnswersField == null)
            {
                return false;
            }

            var answers = AnswersField.GetValue(menu)
                as List<MultiAnswerOptionGUI>;
            if (answers == null ||
                answers.Count != remoteChoiceMenuOptions.Count ||
                answers.Count != remoteChoiceMenuAnswerIds.Count)
            {
                return false;
            }

            for (int i = 0; i < answers.Count; i++)
            {
                if (!object.ReferenceEquals(
                        answers[i],
                        remoteChoiceMenuOptions[i]) ||
                    !string.Equals(
                        AnswerIdField?.GetValue(answers[i]) as string,
                        remoteChoiceMenuAnswerIds[i],
                        System.StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool TryResolveOwnedChoice(
            CSteamID senderID,
            CharacterActorContext actor,
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText,
            out MultiAnswerGUI menu,
            out CharacterActorScope scope)
        {
            menu = null;
            scope = null;
            if (senderID == CSteamID.Nil || actor == null ||
                menuOwnerSteamId == 0UL || menuGeneration == 0UL ||
                menuOwnerSteamId != remoteChoiceMenuOwnerSteamId ||
                !IsActorAdmissionCurrent(
                    remoteChoiceMenuOwnerActor,
                    menuOwnerSteamId) ||
                menuGeneration != remoteChoiceMenuGeneration ||
                remoteChoiceMenu == null ||
                !remoteChoiceMenuActors.TryGetValue(
                    senderID.m_SteamID,
                    out CharacterActorContext admittedActor) ||
                !IsSameActorBinding(admittedActor, actor) ||
                !object.ReferenceEquals(
                    GetCurrentMultiAnswer(),
                    remoteChoiceMenu) ||
                !remoteChoiceMenu.gameObject.activeInHierarchy ||
                !TryValidateAnswer(
                    remoteChoiceMenu,
                    choiceIndex,
                    choiceText,
                    remoteChoiceMenuOptions,
                    remoteChoiceMenuAnswerIds,
                    out MultiAnswerOptionGUI _))
            {
                LogRemoteChoiceRejection(
                    "no exact live menu/session ownership");
                return false;
            }

            if (!TryEnterRemoteAnswerActor(
                    senderID,
                    admittedActor,
                    out scope,
                    out CharacterHandleFailure failure))
            {
                LogRemoteChoiceRejection(
                    "owned menu actor binding " + failure);
                return false;
            }

            menu = remoteChoiceMenu;
            return true;
        }

        private static bool TryValidateAnswer(
            MultiAnswerGUI menu,
            int choiceIndex,
            string choiceText,
            List<MultiAnswerOptionGUI> expectedOptions,
            IReadOnlyList<string> expectedAnswerIds,
            out MultiAnswerOptionGUI option)
        {
            option = null;
            if (menu == null || AnswersField == null)
                return false;

            var answers = AnswersField.GetValue(menu)
                as List<MultiAnswerOptionGUI>;
            if (answers == null || choiceIndex < 0 ||
                choiceIndex >= answers.Count)
            {
                return false;
            }

            option = answers[choiceIndex];
            string answerId = AnswerIdField?.GetValue(option) as string;
            if (string.IsNullOrEmpty(answerId) ||
                (choiceText != null &&
                 !string.Equals(
                     answerId,
                     choiceText,
                     System.StringComparison.Ordinal)))
            {
                option = null;
                return false;
            }

            if (expectedOptions == null || expectedAnswerIds == null)
                return true;
            if (answers.Count != expectedOptions.Count ||
                answers.Count != expectedAnswerIds.Count)
            {
                option = null;
                return false;
            }

            for (int i = 0; i < answers.Count; i++)
            {
                string currentId =
                    AnswerIdField?.GetValue(answers[i]) as string;
                if (!object.ReferenceEquals(
                        answers[i],
                        expectedOptions[i]) ||
                    !string.Equals(
                        currentId,
                        expectedAnswerIds[i],
                        System.StringComparison.Ordinal))
                {
                    option = null;
                    return false;
                }
            }

            return true;
        }

        private static bool TrySnapshotAnswers(
            MultiAnswerGUI menu,
            List<MultiAnswerOptionGUI> options,
            List<string> answerIds)
        {
            options.Clear();
            answerIds.Clear();
            if (menu == null || AnswersField == null ||
                AnswerIdField == null)
            {
                return false;
            }

            var answers = AnswersField.GetValue(menu)
                as List<MultiAnswerOptionGUI>;
            if (answers == null || answers.Count == 0 ||
                answers.Count > 64)
            {
                return false;
            }

            for (int i = 0; i < answers.Count; i++)
            {
                string answerId = AnswerIdField.GetValue(answers[i])
                    as string;
                if (answers[i] == null || string.IsNullOrEmpty(answerId))
                {
                    options.Clear();
                    answerIds.Clear();
                    return false;
                }
                options.Add(answers[i]);
                answerIds.Add(answerId);
            }

            return true;
        }

        private static void ClearRemoteChoiceMenuOwnership()
        {
            retainedNativeChoiceMenu.Reset();
            remoteChoiceMenuActors.Clear();
            remoteChoiceMenuOptions.Clear();
        }

        private static IReadOnlyList<string> ToAnswerIds(
            List<AnswerVisualData> answers)
        {
            if (answers == null)
                return null;

            var answerIds = new List<string>(answers.Count);
            for (int i = 0; i < answers.Count; i++)
                answerIds.Add(answers[i]?.id);
            return answerIds;
        }

        private static bool MatchesExpectedAnswerIds(
            IReadOnlyList<string> actual,
            List<string> expected)
        {
            if (actual == null || expected == null ||
                actual.Count != expected.Count || actual.Count == 0)
            {
                return false;
            }
            for (int i = 0; i < actual.Count; i++)
            {
                if (!string.Equals(
                        actual[i],
                        expected[i],
                        System.StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsActorAdmissionCurrent(
            CharacterActorContext actor,
            ulong expectedSteamId)
        {
            return actor != null && expectedSteamId != 0UL &&
                   actor.SteamId == expectedSteamId &&
                   actor.TryResume(
                       out SteamIdCharacterHandle handle,
                       out CharacterHandleFailure _) &&
                   handle != null && handle.SteamId == expectedSteamId;
        }

        private static bool TryReadChoiceEligibility(
            MultiAnswerOptionGUI option,
            out bool eligible)
        {
            eligible = false;
            if (option == null || AnswerCanBePickedField == null ||
                AnswerWidgetField == null)
            {
                return false;
            }

            try
            {
                object canBePicked =
                    AnswerCanBePickedField.GetValue(option);
                UIWidget widget =
                    AnswerWidgetField.GetValue(option) as UIWidget;
                if (!(canBePicked is bool) || widget == null)
                    return false;

                eligible = (bool)canBePicked && widget.alpha >= 0.5f;
                return true;
            }
            catch (System.Exception)
            {
                return false;
            }
        }

        private static bool TryEnterLocalChoiceActor(
            out CharacterActorContext actor,
            out CharacterActorScope scope)
        {
            actor = null;
            scope = null;
            ulong localSteamId = SteamUser.GetSteamID().m_SteamID;
            return localSteamId != 0UL &&
                   DialogueSync.Instance?.TryCaptureLocalDialogueActor(
                       out actor) == true &&
                   actor != null && actor.SteamId == localSteamId &&
                   actor.TryEnter(
                       out scope,
                       out CharacterHandleFailure _) &&
                   scope != null && scope.SteamId == localSteamId;
        }

        private static void ConsumeRemoteChoiceMenuOwnership()
        {
            MultiAnswerGUI consumed = remoteChoiceMenu;
            BlockChoiceMenuAndClearOwnership(consumed);
        }

        private static void BlockChoiceMenuAndClearOwnership(
            MultiAnswerGUI menu)
        {
            if (menu != null && menu.gameObject.activeInHierarchy)
                blockedRemoteChoiceMenu = menu;
            ClearRemoteChoiceMenuOwnership();
        }

        private static void InvalidateCurrentChoiceMenuOwnership(
            bool preserveExactLocalMenu)
        {
            MultiAnswerGUI menu = remoteChoiceMenu;
            if (menu == null)
                return;

            bool exactLocalMenu =
                remoteChoiceMenuOwnerSteamId != 0UL &&
                remoteChoiceMenuGeneration != 0UL &&
                remoteChoiceMenuOwnerSteamId ==
                    SteamUser.GetSteamID().m_SteamID &&
                IsCurrentChoiceMenuSnapshotLive(menu);
            if (preserveExactLocalMenu && exactLocalMenu)
                return;

            BlockChoiceMenuAndClearOwnership(menu);
        }

        private static bool ShouldBlockCurrentChoiceMenuInput()
        {
            MultiAnswerGUI current = GetCurrentMultiAnswer();
            bool blocked = current != null &&
                (object.ReferenceEquals(current, blockedRemoteChoiceMenu) ||
                 (object.ReferenceEquals(current, remoteChoiceMenu) &&
                  remoteChoiceMenuGeneration == 0UL &&
                  remoteChoiceMenuOwnerSteamId != 0UL &&
                  remoteChoiceMenuOwnerSteamId !=
                    SteamUser.GetSteamID().m_SteamID));
            if (blocked)
            {
                LogRemoteChoiceRejection(
                    "input arrived before exact menu lifetime binding");
            }
            return blocked;
        }

        private static bool TryConsumeLocallyClaimedRemoteChoice(
            MultiAnswerGUI menu,
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText)
        {
            bool matches =
                object.ReferenceEquals(
                    locallyClaimedRemoteChoiceMenu,
                    menu) &&
                locallyClaimedRemoteChoiceOwnerSteamId ==
                    menuOwnerSteamId &&
                locallyClaimedRemoteChoiceGeneration == menuGeneration &&
                locallyClaimedRemoteChoiceIndex == choiceIndex &&
                string.Equals(
                    locallyClaimedRemoteChoiceText,
                    choiceText,
                    System.StringComparison.Ordinal);
            ClearLocallyClaimedRemoteChoice();
            return matches;
        }

        private static bool IsLocallyClaimedRemoteChoiceHandoff(
            MultiAnswerGUI menu,
            string choiceText)
        {
            return object.ReferenceEquals(
                       locallyClaimedRemoteChoiceMenu,
                       menu) &&
                   locallyClaimedRemoteChoiceOption != null &&
                   locallyClaimedRemoteChoiceOption
                       .GetComponentInParent<MultiAnswerGUI>() == menu &&
                   locallyClaimedRemoteChoiceOwnerSteamId != 0UL &&
                   locallyClaimedRemoteChoiceGeneration != 0UL &&
                   locallyClaimedRemoteChoiceIndex >= 0 &&
                   IsActorAdmissionCurrent(
                       locallyClaimedRemoteChoiceOwnerActor,
                       locallyClaimedRemoteChoiceOwnerSteamId) &&
                   IsActorAdmissionCurrent(
                       locallyClaimedRemoteChoiceChooserActor,
                       SteamUser.GetSteamID().m_SteamID) &&
                   string.Equals(
                       AnswerIdField?.GetValue(
                           locallyClaimedRemoteChoiceOption) as string,
                       choiceText,
                       System.StringComparison.Ordinal) &&
                   string.Equals(
                       locallyClaimedRemoteChoiceText,
                       choiceText,
                       System.StringComparison.Ordinal);
        }

        private static bool TryTakeLocallyClaimedChoiceHandoff(
            MultiAnswerGUI menu,
            string choiceText,
            out ulong menuOwnerSteamId,
            out ulong menuGeneration,
            out int choiceIndex)
        {
            menuOwnerSteamId = 0UL;
            menuGeneration = 0UL;
            choiceIndex = -1;
            if (!IsLocallyClaimedRemoteChoiceHandoff(menu, choiceText))
                return false;

            menuOwnerSteamId = locallyClaimedRemoteChoiceOwnerSteamId;
            menuGeneration = locallyClaimedRemoteChoiceGeneration;
            choiceIndex = locallyClaimedRemoteChoiceIndex;
            ClearLocallyClaimedRemoteChoice();
            return true;
        }

        /// <summary>
        /// Reads, before the native option debits, what the click will charge. The game's objects are copied into the
        /// answer shape of <see cref="DialoguePaidAnswer"/> and the Steam-free reader walks it the way the native debit
        /// does. A missing answer data means the native option charges nothing; a fault while copying stops the click.
        /// </summary>
        private static DialoguePaidChoicePriceClass ReadPaidChoicePrice(
            MultiAnswerOptionGUI option,
            out string priceDigest)
        {
            priceDigest = null;
            if (option == null || AnswerDataField == null)
                return DialoguePaidChoicePriceClass.Free;

            try
            {
                var data = AnswerDataField.GetValue(option) as AnswerVisualData;
                if (data == null)
                    return DialoguePaidChoicePriceClass.Free;

                return DialoguePriceReader.Read(ToPaidAnswer(data), out priceDigest);
            }
            catch (System.Exception)
            {
                priceDigest = null;
                return DialoguePaidChoicePriceClass.Unreadable;
            }
        }

        private static DialoguePaidAnswer ToPaidAnswer(AnswerVisualData data)
        {
            if (data.link_to_answer_data == null)
                return DialoguePaidAnswer.Single(false, DialoguePrice.None);

            if (!(data is MultipleAnswerVisualData))
            {
                return DialoguePaidAnswer.Single(
                    true,
                    ToPaidPrice(data.link_to_answer_data.d_price));
            }

            return DialoguePaidAnswer.MultipleFrom(
                true,
                data.answer_visual_datas,
                visualPart =>
                {
                    AnswerData linked = visualPart?.link_to_answer_data;
                    return linked == null
                        ? DialoguePaidPart.Unlinked
                        : new DialoguePaidPart(true, ToPaidPrice(linked.d_price));
                });
        }

        private static DialoguePrice ToPaidPrice(SmartRes price)
        {
            if (price == null)
                return DialoguePrice.None;

            switch (price.res_type)
            {
                case SmartRes.ResType.Item:
                    return DialoguePrice.Item(
                        price.item?.id,
                        price.item != null ? price.item.value : 0);
                case SmartRes.ResType.GameRes:
                    GameResAtom atom = price.res;
                    return DialoguePrice.GameRes(
                        atom?.type,
                        atom != null ? atom.value : 0f);
                default:
                    return DialoguePrice.None;
            }
        }

        /// <summary>
        /// Files the receipt of a paid answer for the local menu owner. False, with a log line and nothing filed, when the
        /// dialogue component is missing or the ledger refuses the click; the caller then stops the click before the
        /// native option debits.
        /// </summary>
        private static bool TryReservePaidChoice(
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            string answerId,
            string priceDigest,
            out DialoguePaidChoiceClaim claim)
        {
            claim = null;
            PeerSessionKey ownerKey = default(PeerSessionKey);
            DialoguePaidChoiceResult result = DialoguePaidChoiceResult.None;
            bool reserved = false;
            try
            {
                reserved = DialogueSync.Instance != null &&
                    DialogueSync.Instance.TryReservePaidChoice(
                        menuOwnerSteamId,
                        menuGeneration,
                        answerId,
                        priceDigest,
                        out ownerKey,
                        out result);
            }
            catch (System.Exception)
            {
                reserved = false;
            }

            if (!reserved)
            {
                LogRemoteChoiceRejection(
                    "a paid answer could not be reserved before its debit (" + result + ")");
                return false;
            }

            claim = new DialoguePaidChoiceClaim(ownerKey, menuGeneration, answerId);
            return true;
        }

        /// <summary>
        /// Takes the hand-off of the paid click in flight, for the answer it names, at the first prefix of the callback
        /// (<paramref name="atGuard"/>) or at the hand-off prefix. The claim takes it and marks its receipt debited on
        /// the key it was filed under (<see cref="DialoguePaidChoiceClaim.TakeHandoff"/>, executed by the tests). True
        /// once per hand-off: the caller must then let the branch run, whatever the mark said.
        /// </summary>
        private static bool TakePaidHandoff(string answer, bool atGuard)
        {
            DialoguePaidChoiceClaim claim = activePaidChoice;
            return claim != null && claim.TakeHandoff(answer, atGuard, MarkPaidChoiceDebited);
        }

        private static bool MarkPaidChoiceDebited(PeerSessionKey owner, ulong menuGeneration, string answerId)
        {
            return DialogueSync.Instance != null &&
                DialogueSync.Instance.TryMarkPaidChoiceDebited(owner, menuGeneration, answerId);
        }

        /// <summary>
        /// Settles the receipt of a click when the native option has returned. A receipt whose hand-off was reached
        /// but could not be marked is kept like one whose call threw: the debit did run, the ledger could not be told,
        /// so the receipt is never released as "nothing was taken". Never throws.
        /// </summary>
        private static void SettlePaidChoice(
            LocalChoiceExecutionState state,
            bool nativeCallThrew)
        {
            DialoguePaidChoiceClaim claim = state?.PaidChoice;
            if (claim == null)
                return;

            state.PaidChoice = null;
            if (object.ReferenceEquals(activePaidChoice, claim))
                activePaidChoice = null;
            try
            {
                DialogueSync.Instance?.SettlePaidChoice(
                    claim.Owner,
                    claim.Generation,
                    claim.AnswerId,
                    nativeCallThrew || (claim.HandedOff && !claim.LedgerMarked));
            }
            catch (System.Exception)
            {
                CoopMod.Logger.LogWarning(
                    "[OnlineDialogue] A paid answer could not be settled; its receipt stays held");
            }
        }

        private static void ClearLocallyClaimedRemoteChoice()
        {
            locallyClaimedRemoteChoiceMenu = null;
            locallyClaimedRemoteChoiceOwnerSteamId = 0UL;
            locallyClaimedRemoteChoiceGeneration = 0UL;
            locallyClaimedRemoteChoiceIndex = -1;
            locallyClaimedRemoteChoiceText = null;
            locallyClaimedRemoteChoiceOption = null;
            locallyClaimedRemoteChoiceOwnerActor = null;
            locallyClaimedRemoteChoiceChooserActor = null;
        }

        private static bool IsSameActorBinding(
            CharacterActorContext left,
            CharacterActorContext right)
        {
            return left != null && right != null &&
                   left.IsSameCurrentAdmissionAs(right);
        }

        private static void LogRemoteChoiceRejection(string reason)
        {
            if (remoteChoiceDiagnosticCount >=
                MaxRemoteChoiceDiagnostics)
            {
                return;
            }

            remoteChoiceDiagnosticCount++;
            CoopMod.Logger.LogWarning(
                "[OnlineDialogue] Rejected remote choice: " + reason +
                (remoteChoiceDiagnosticCount ==
                    MaxRemoteChoiceDiagnostics
                    ? " (further remote-choice diagnostics suppressed)"
                    : string.Empty));
        }

        private static void NotifyLocalAnswerHover(
            MultiAnswerOptionGUI option,
            bool focused)
        {
            MultiAnswerGUI current = GetCurrentMultiAnswer();
            if (current == null ||
                IsRemoteAnswerPresentation(current) ||
                AnswersField == null)
            {
                return;
            }

            var answers = AnswersField.GetValue(current)
                as List<MultiAnswerOptionGUI>;
            int index = answers?.IndexOf(option) ?? -1;
            if (index < 0)
                return;

            int nextIndex = focused
                ? index
                : (localAnswerHoverIndex == index ? -1 : localAnswerHoverIndex);
            if (nextIndex == localAnswerHoverIndex)
                return;

            localAnswerHoverIndex = nextIndex;
            DialogueSync.Instance?.NotifyDialogueHover(nextIndex);
        }

        private static void SetAnswerFocused(
            MultiAnswerOptionGUI option,
            bool focused)
        {
            try
            {
                var button = AnswerButtonField?.GetValue(option) as UIButton;
                var widget = AnswerWidgetField?.GetValue(option) as UIWidget;
                if (button == null || widget == null)
                    return;

                int startSize =
                    (int)(AnswerStartSizeField?.GetValue(option) ?? widget.width);
                int focusDelta =
                    (int)(AnswerFocusDeltaField?.GetValue(option) ?? 0);
                Color defaultColor =
                    (Color)(AnswerDefaultColorField?.GetValue(option) ??
                            button.defaultColor);

                button.defaultColor =
                    focused ? button.hover : defaultColor;
                widget.ChangeSize(
                    focused ? startSize + focusDelta : startSize,
                    widget.height,
                    0.1f,
                    null,
                    0f);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[OnlineDialogue] Failed to mirror answer highlight: " +
                    ex.Message);
            }
        }

        private static bool SafeGetKeyDown(KeyCode key)
        {
            try { return Input.GetKeyDown(key); }
            catch { return false; }
        }

        private static bool HasLocalAdvanceInput()
        {
            return Input.GetMouseButtonDown(0)
                || LazyInput.GetKeyDown(GameKey.Select)
                || LazyInput.GetKeyDown(GameKey.Back)
                || SafeGetKeyDown(KeyCode.Space)
                || SafeGetKeyDown(KeyCode.Return);
        }
    }
}
