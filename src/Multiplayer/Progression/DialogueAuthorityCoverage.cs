using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One reviewed way a dialogue is started, driven, answered or ended.
    ///
    /// The runtime combines retained per-owner records with legacy dialogue
    /// presentation paths, and "who may drive a conversation" has a different
    /// answer at each entry point. This inventory records the current rule and
    /// remaining gaps per entry point so a new one cannot appear without a row.
    /// The numbers are part of the contract: contiguous from one, never reused.
    /// </summary>
    internal enum DialoguePath : byte
    {
        /// <summary>Not a path. The refused value; it never has a row.</summary>
        None = 0,

        /// <summary>The acting peer announces an NPC interaction it has already decided to run.</summary>
        NpcInteractStart = 1,

        /// <summary>A client's Donkey interaction, which the host approves before the client runs it.</summary>
        NpcDonkeyRequest = 2,

        /// <summary>The acting peer returns the NPC's presentation after its player-bound flow ends.</summary>
        NpcInteractComplete = 3,

        /// <summary>The start announced after a successful native NPC interaction.</summary>
        DialogueStartAnnounce = 4,

        /// <summary>The initial owner every peer derives for a cutscene that starts on each machine.</summary>
        CutsceneSharedOwner = 5,

        /// <summary>A session opened as a side effect of an advance, a choice or an option list.</summary>
        ImplicitSessionFromAdvance = 6,

        /// <summary>The local player dismisses a speech bubble.</summary>
        SpeechAdvanceLocal = 7,

        /// <summary>A peer's bubble dismissal is applied here.</summary>
        SpeechAdvanceRemote = 8,

        /// <summary>Player speech and the answer menu are anchored to the player who advanced last.</summary>
        SpeechOwnerAnchor = 9,

        /// <summary>A spoken line relayed from the machine whose script produced it.</summary>
        AmbientLineRelay = 10,

        /// <summary>The local machine publishes the answer list it is showing.</summary>
        OptionsPublish = 11,

        /// <summary>A peer's answer list is installed as the one menu grant.</summary>
        OptionsInstall = 12,

        /// <summary>The read-only copy of a peer's menu refuses local input.</summary>
        ObserverMenuReadOnly = 13,

        /// <summary>The local player answers a menu it owns.</summary>
        ChoiceLocalOwned = 14,

        /// <summary>The local player answers a real menu that a peer owns.</summary>
        ChoiceLocalOnRemoteOwnedMenu = 15,

        /// <summary>A peer's answer is applied to the menu on this machine.</summary>
        ChoiceRemoteApplied = 16,

        /// <summary>An answer that arrived before its option list is held as a candidate.</summary>
        ChoiceEarlyCandidate = 17,

        /// <summary>An answer buffered for a deferred cutscene and replayed during catch-up.</summary>
        ChoiceDeferredCutsceneReplay = 18,

        /// <summary>An answer buffered for a deferred NPC interaction and replayed on activation.</summary>
        ChoiceDeferredNpcReplay = 19,

        /// <summary>The local highlighted answer is published.</summary>
        HoverPublish = 20,

        /// <summary>A peer's highlighted answer is shown on its read-only menu copy.</summary>
        HoverApply = 21,

        /// <summary>The local machine announces the end of a dialogue it owns.</summary>
        EndLocalOwner = 22,

        /// <summary>A peer's end closes the session here.</summary>
        EndRemote = 23,

        /// <summary>The session is closed when the locally mirrored cutscene script finishes.</summary>
        EndMirroredCutscene = 24,

        /// <summary>State bound to an actor that left or was readmitted is dropped by the poll.</summary>
        ActorPrune = 25,

        /// <summary>A released peer's menu high-water entry is retired.</summary>
        PeerForget = 26,

        /// <summary>A spoken line is copied into the chat log.</summary>
        ChatCaptureSpeech = 27,

        /// <summary>A chosen answer is copied into the chat log.</summary>
        ChatCaptureChoice = 28,

        /// <summary>A corner-talk line is copied into the chat log.</summary>
        ChatCaptureCornerTalk = 29,

        /// <summary>Same-screen co-op: which of the two local players an interaction belongs to.</summary>
        LocalCoopInteractGate = 30,

        /// <summary>Same-screen co-op: the answer menu is placed over the interacting player.</summary>
        LocalCoopAnswerAnchor = 31,

        /// <summary>Same-screen co-op: a speech bubble is placed over the interacting player.</summary>
        LocalCoopSpeechAnchor = 32,

        /// <summary>Same-screen co-op: a spoken line is placed over the interacting player.</summary>
        LocalCoopSayAnchor = 33,

        /// <summary>Same-screen co-op: the interacting player is released when the last window closes.</summary>
        LocalCoopInteractionRelease = 34
    }

    /// <summary>
    /// Which players a path lets through. The same vocabulary states the rule
    /// the code applies today and the rule the path must end up with, so the
    /// distance between the two is a comparison and not a paragraph. Zero is
    /// the value a forgotten assignment produces and is never a rule.
    /// </summary>
    internal enum DialogueInitiatorRule : byte
    {
        /// <summary>No rule recorded. Refused for every row.</summary>
        Unrecorded = 0,

        /// <summary>Only the player who owns the session or the menu.</summary>
        OwnerOnly = 1,

        /// <summary>Whoever advanced the dialogue last, which any participant can become.</summary>
        LastAdvancer = 2,

        /// <summary>
        /// Every admitted peer. The sender is authenticated and admitted, and
        /// nothing compares it with the owner of the session it acts on. As a
        /// rule in force today this is the open gap; it is never a target.
        /// </summary>
        AnyAdmittedPeer = 3,

        /// <summary>Only a player who is merely observing is stopped; every participant passes.</summary>
        ObserverBlocked = 4,

        /// <summary>The host approves the request before the requester acts.</summary>
        HostApproved = 5,

        /// <summary>No player chooses to take the path: local display, capture or lifecycle.</summary>
        NotApplicable = 6
    }

    /// <summary>
    /// What the receiving machine checks before it acts on the message of a
    /// path. Admission alone says who sent a message, not whether that sender
    /// may act on the session it names, so the two are recorded separately.
    /// </summary>
    internal enum DialogueReceiverCheck : byte
    {
        /// <summary>Not recorded. Refused.</summary>
        Unrecorded = 0,

        /// <summary>Nothing is received on this path: it runs on one machine or only sends.</summary>
        NoReceiver = 1,

        /// <summary>The sender is an admitted remote actor. Nothing about the session is compared.</summary>
        AdmittedActor = 2,

        /// <summary>Admitted, and compared with the actor or presentation already bound on this machine.</summary>
        AdmittedActorAndBoundSession = 3,

        /// <summary>Admitted, and the menu owner, generation, index and answer identities must match the grant.</summary>
        AdmittedActorAndMenuGrant = 4,

        /// <summary>
        /// Admitted, with a speaker that resolves locally, a player line spoken only
        /// by the sender's own avatar, an NPC line not named by another owner's
        /// interaction, and a line not seen a moment ago.
        /// </summary>
        AdmittedActorAndSpeaker = 5,

        /// <summary>The sender is the interaction's owner (or the host relaying it) and the NPC identity matches.</summary>
        OwnerSenderAndNpcIdentity = 6,

        /// <summary>The host's approval is required before the requester's machine runs anything.</summary>
        HostApproval = 7
    }

    /// <summary>
    /// How the rule in force today compares with the target rule. It describes
    /// code that exists elsewhere, as read by a reviewer; this table enforces
    /// nothing at runtime.
    /// </summary>
    internal enum DialogueCoverageStatus : byte
    {
        /// <summary>Not a status. The value a forgotten assignment produces; refused.</summary>
        None = 0,

        /// <summary>The target rule is what the code applies on this path.</summary>
        Enforced = 1,

        /// <summary>Something limits the path, but it is not the whole target rule or it lacks a binding the rule needs.</summary>
        Partial = 2,

        /// <summary>The rule in force is weaker than the target. A recorded gap with a backlog item.</summary>
        Open = 3,

        /// <summary>
        /// Runs on one machine, sends nothing and decides nothing about a
        /// peer's session: chat capture and same-screen co-op placement.
        /// </summary>
        Presentation = 4
    }

    /// <summary>
    /// Whose character pays when a priced answer is taken on a path. A price is
    /// per character, so "the answer was applied" says nothing about who was
    /// charged; the native option charges the machine that clicked.
    /// </summary>
    internal enum DialoguePaymentEffect : byte
    {
        /// <summary>Not recorded. Refused.</summary>
        Unrecorded = 0,

        /// <summary>The path charges nobody.</summary>
        NoDebit = 1,

        /// <summary>The chooser's own machine charges the chooser, although another player owns the dialogue.</summary>
        ChooserLocalDebit = 2,

        /// <summary>
        /// The owner's machine charges the owner. A session receipt is filed before the debit, so a failed broadcast
        /// cannot veto a paid branch, but no reservation or receipt crosses the wire: nobody else can check the payment.
        /// </summary>
        OwnerDebit = 3,

        /// <summary>The menu callback is invoked directly, so the option's price and eligibility check never run here.</summary>
        DebitBypassed = 4
    }

    /// <summary>
    /// What a registered Harmony patch can do to the native call it targets.
    /// A patch that can skip the call can change who is able to drive a
    /// dialogue, so the strongest effect of each site is part of the review.
    /// </summary>
    internal enum DialoguePatchEffect : byte
    {
        /// <summary>Not recorded. Refused.</summary>
        None = 0,

        /// <summary>Runs before or after the native call, which always executes.</summary>
        WrapsNative = 1,

        /// <summary>Has a prefix that may skip the native call.</summary>
        MaySkipNative = 2,

        /// <summary>Has a transpiler that rewrites the native body.</summary>
        RewritesNative = 3
    }

    /// <summary>
    /// How a patch names its target. A target chosen at runtime is invisible
    /// to a reader of attributes, so it is registered as its own kind and the
    /// harness has to find it by other means.
    /// </summary>
    internal enum DialoguePatchBinding : byte
    {
        /// <summary>Not recorded. Refused.</summary>
        None = 0,

        /// <summary>The target is named by a <c>HarmonyPatch</c> attribute.</summary>
        Attribute = 1,

        /// <summary>The target is returned by a <c>TargetMethod</c> of the patch class.</summary>
        RuntimeTargetMethod = 2
    }

    /// <summary>
    /// Why a file patches a watched native method. The dialogue natives are
    /// shared with other features (every window closes through one method),
    /// and a patch that serves another feature is reviewed as such instead of
    /// being left out of the count.
    /// </summary>
    internal enum DialoguePatchRole : byte
    {
        /// <summary>Not recorded. Refused.</summary>
        None = 0,

        /// <summary>The file takes part in a dialogue path and at least one row names it.</summary>
        Dialogue = 1,

        /// <summary>The file patches the method for another feature and no row names it.</summary>
        OtherFeature = 2
    }

    /// <summary>
    /// Fixed reasons a coverage table is rejected. They are bounded codes for
    /// a build-time contract check and never contain peer-controlled text.
    /// </summary>
    internal enum DialogueCoverageFault : byte
    {
        None = 0,

        /// <summary>A table reference is missing.</summary>
        TableMissing = 1,

        /// <summary>The opcode list is malformed, duplicated or out of order.</summary>
        OpcodeTableInvalid = 2,

        /// <summary>A watched native method is malformed, duplicated or out of order.</summary>
        WatchedMethodInvalid = 3,

        /// <summary>There is not exactly one row per declared path.</summary>
        RowCountMismatch = 4,

        /// <summary>A row is not at its path's position, which also catches a duplicate, a missing or an undeclared path.</summary>
        RowOutOfOrder = 5,

        /// <summary>The entry site is not written as <c>File.cs#Method</c> or <c>File.cs#Class.Method</c>.</summary>
        EntrySiteMalformed = 6,

        /// <summary>The handler site is present and malformed, or equal to the entry site.</summary>
        HandlerSiteMalformed = 7,

        /// <summary>Two rows name the same pair of sites, so one of them describes nothing of its own.</summary>
        SitePairDuplicate = 8,

        /// <summary>A row names an opcode that is not in the dialogue opcode list.</summary>
        OpcodeUnknown = 9,

        /// <summary>The rule in force today is missing or not a declared value.</summary>
        RuleUnknown = 10,

        /// <summary>The target rule is missing or not a declared value.</summary>
        TargetRuleUnknown = 11,

        /// <summary>The target rule lets every admitted peer through, which is the gap and not a goal.</summary>
        TargetIsNoRestriction = 12,

        /// <summary>Exactly one of the two rules says that no player chooses the path.</summary>
        RuleApplicabilityMismatch = 13,

        /// <summary>The receiver check is missing or not a declared value.</summary>
        ReceiverCheckUnknown = 14,

        /// <summary>A row without an opcode claims that a receiver checks something.</summary>
        ReceiverWithoutOpcode = 15,

        /// <summary>Host approval is the rule without being the receiver check, or the reverse.</summary>
        HostApprovalMismatch = 16,

        /// <summary>The status is missing or not a declared value.</summary>
        StatusUnknown = 17,

        /// <summary>The payment effect is missing or not a declared value.</summary>
        PaymentUnknown = 18,

        /// <summary>A presentation row carries an opcode, a rule, a receiver check, a payment or a backlog item.</summary>
        PresentationCarriesAuthority = 19,

        /// <summary>A row is declared enforced although its two rules differ or no player chooses the path.</summary>
        EnforcedWithoutRule = 20,

        /// <summary>A row is declared open although its two rules are the same.</summary>
        OpenWithoutGap = 21,

        /// <summary>A partial or open row has no known backlog item, or an enforced or presentation row carries one.</summary>
        BacklogIdInvalid = 22,

        /// <summary>A payment effect is recorded on a path that carries no choice.</summary>
        PaymentWithoutChoice = 23,

        /// <summary>A path that charges someone is declared enforced although no wire reservation or receipt exists.</summary>
        PaymentDeclaredEnforced = 24,

        /// <summary>A chooser-local debit is not open, or a bypass is outside an open/partial gap.</summary>
        PaymentGapNotOpen = 25,

        /// <summary>A dialogue opcode has no row.</summary>
        OpcodeUncovered = 26,

        /// <summary>A backlog item owns no row, so the list claims work the table does not show.</summary>
        BacklogIdUnused = 27,

        /// <summary>A patch site is malformed or targets a method that is not watched.</summary>
        PatchSiteInvalid = 28,

        /// <summary>The patch sites are not strictly ascending, which also catches a duplicate.</summary>
        PatchSiteOutOfOrder = 29,

        /// <summary>A patch site's role contradicts the rows: a dialogue file no row names, or another feature's file a row names.</summary>
        PatchSiteRoleMismatch = 30
    }

    /// <summary>
    /// The recorded review of one path. Sites are text and are resolved by the
    /// harness only: nothing here can call the code it describes.
    /// </summary>
    internal readonly struct DialogueCoverageRow
    {
        internal DialogueCoverageRow(
            DialoguePath path,
            string opcode,
            DialogueInitiatorRule ruleToday,
            DialogueInitiatorRule targetRule,
            DialogueReceiverCheck receiverCheck,
            DialogueCoverageStatus status,
            DialoguePaymentEffect payment,
            string entrySite,
            string handlerSite,
            string backlogId)
        {
            Path = path;
            Opcode = opcode ?? string.Empty;
            RuleToday = ruleToday;
            TargetRule = targetRule;
            ReceiverCheck = receiverCheck;
            Status = status;
            Payment = payment;
            EntrySite = entrySite ?? string.Empty;
            HandlerSite = handlerSite ?? string.Empty;
            BacklogId = backlogId ?? string.Empty;
        }

        internal DialoguePath Path { get; }

        /// <summary>The name of the opcode that carries the path; empty when nothing is sent.</summary>
        internal string Opcode { get; }

        /// <summary>Which players the code of this revision lets through.</summary>
        internal DialogueInitiatorRule RuleToday { get; }

        /// <summary>
        /// Which players the path must let through once dialogue ownership is
        /// converted. It restates the backlog requirement and is revised with
        /// it; it is not a decision this table makes.
        /// </summary>
        internal DialogueInitiatorRule TargetRule { get; }

        internal DialogueReceiverCheck ReceiverCheck { get; }

        internal DialogueCoverageStatus Status { get; }

        internal DialoguePaymentEffect Payment { get; }

        /// <summary>Where the path begins, as <c>File.cs#Method</c> or <c>File.cs#Class.Method</c>.</summary>
        internal string EntrySite { get; }

        /// <summary>The method the entry hands over to, in the same form; empty when there is none worth naming.</summary>
        internal string HandlerSite { get; }

        /// <summary>The backlog item that owns the remaining work; empty for an enforced or presentation row.</summary>
        internal string BacklogId { get; }
    }

    /// <summary>The reviewed Harmony patch methods one file has on one watched native method.</summary>
    internal readonly struct DialoguePatchSite
    {
        internal DialoguePatchSite(
            string nativeTarget,
            string patchFile,
            DialoguePatchBinding binding,
            int patchMethods,
            DialoguePatchEffect effect,
            DialoguePatchRole role)
        {
            NativeTarget = nativeTarget ?? string.Empty;
            PatchFile = patchFile ?? string.Empty;
            Binding = binding;
            PatchMethods = patchMethods;
            Effect = effect;
            Role = role;
        }

        /// <summary>The patched native <c>Type.Method</c>.</summary>
        internal string NativeTarget { get; }

        /// <summary>The patch file, relative to the source root, with forward slashes.</summary>
        internal string PatchFile { get; }

        internal DialoguePatchBinding Binding { get; }

        /// <summary>
        /// How many patch methods of that file reach the target. A second
        /// prefix in an already registered file changes this number, so it
        /// cannot arrive unreviewed. A runtime-chosen target has no attribute
        /// that ties a method to it, so for that binding the number is every
        /// patch method of the file, whether it is recognized by its
        /// conventional name or by a kind attribute.
        /// </summary>
        internal int PatchMethods { get; }

        /// <summary>The strongest effect any of those methods has on the target.</summary>
        internal DialoguePatchEffect Effect { get; }

        internal DialoguePatchRole Role { get; }
    }

    /// <summary>
    /// The closed inventory of every dialogue entry point, with the rule each
    /// one applies today, the rule it has to reach, what its receiver checks
    /// and who pays.
    ///
    /// Until now that knowledge lived in a 2,600-line sync class and seven
    /// patch files, none of which a harness compiles. Nothing stated which
    /// entry points the initiator alone controls, so the conversion to
    /// per-owner sessions had no list to work through and a new patch on the
    /// answer menu could not be told apart from a reviewed one. This table is
    /// the single reviewed statement. It is a declaration, not enforcement:
    /// no handler consults it, nothing is carried on the wire, and an open
    /// row is a recorded gap rather than a claim. Its harness fails when a
    /// dialogue opcode has no row, when a row contradicts itself or names a
    /// method that does not exist, and when a Harmony patch on a watched
    /// native method is added, removed or changed without being registered.
    /// </summary>
    internal static class DialogueAuthorityCoverage
    {
        internal const int MaxIdentifierLength = 64;
        internal const int MaxPatchFileLength = 160;
        internal const int MaxPatchMethodsPerSite = 8;

        /// <summary>The most entries <see cref="FindUncovered"/> returns, so a broken input cannot produce an unbounded report.</summary>
        internal const int MaxUncoveredEntries = 64;

        // Backlog items that may own an unfinished row. A row cannot invent
        // an owner: finishing or re-assigning a gap is an edit to this list.
        internal const string BacklogInteractionCoverage = "P1-20";
        internal const string BacklogDialogueOwnership = "STORY-07";
        internal const string BacklogPaidAnswers = "STORY-30";

        private const string OpAdvance = "DialogueAdvance";
        private const string OpBubble = "DialogueBubble";
        private const string OpChoice = "DialogueChoice";
        private const string OpEnd = "DialogueEnd";
        private const string OpHover = "DialogueHover";
        private const string OpOptions = "DialogueOptions";
        private const string OpStart = "DialogueStart";
        private const string OpNpcInteraction = "NpcInteraction";
        private const string OpNpcInteractionComplete = "NpcInteractionComplete";

        private const string BaseGuiHide = "BaseGUI.Hide";
        private const string CornerTalkSay = "CornerTalkGUI.Say";
        private const string InteractionComponentInteract = "InteractionComponent.Interact";
        private const string MenuOnChosen = "MultiAnswerGUI.OnChosen";
        private const string MenuHideAnyctive = "MultiAnswerGUI.HideAnyctive";
        private const string MenuShowAnswers = "MultiAnswerGUI.ShowAnswers";
        private const string MenuUpdate = "MultiAnswerGUI.Update";
        private const string OptionOnChosen = "MultiAnswerOptionGUI.OnChosen";
        private const string OptionOnFocused = "MultiAnswerOptionGUI.OnFocused";
        private const string OptionOnUnfocused = "MultiAnswerOptionGUI.OnUnfocused";
        private const string BubbleDestroy = "SpeechBubbleGUI.DestroyBubble";
        private const string BubbleDoAnimations = "SpeechBubbleGUI.DoAnimations";
        private const string BubbleShowMessage = "SpeechBubbleGUI.ShowMessage";
        private const string ButtonOnHover = "UIButtonColor.OnHover";
        private const string WorldObjectSay = "WorldGameObject.Say";

        private const string LocalCoopFile = "Patches/LocalCoop/LocalCoopDialoguePatches.cs";
        private const string LocalCoopActivityFile =
            "Patches/LocalCoop/LocalCoopDialogueActivityPatches.cs";
        private const string AmbientFile = "Patches/Online/Dialogue/AmbientSpeechSyncPatches.cs";
        private const string ChatFile = "Patches/Online/Dialogue/DialoguePatches.cs";
        private const string BubblesFile = "Patches/Online/Dialogue/OnlineDialoguePatches.SpeechBubbles.cs";
        private const string OnlineFile = "Patches/Online/Dialogue/OnlineDialoguePatches.cs";
        private const string CutsceneFile = "Patches/Online/Progression/CutsceneSyncPatches.cs";
        private const string CutsceneLocalFlowUiFile =
            "Patches/Online/Progression/CutsceneSyncPatches.LocalFlowUi.cs";

        private static readonly string[] BacklogTable =
        {
            BacklogInteractionCoverage,
            BacklogDialogueOwnership,
            BacklogPaidAnswers
        };

        // Every opcode that carries dialogue. Ordinal order. The harness reads
        // the opcode enum as text and fails when a member of the dialogue
        // block, or a member named like one, is missing here.
        private static readonly string[] OpcodeTable =
        {
            OpAdvance,
            OpBubble,
            OpChoice,
            OpEnd,
            OpHover,
            OpOptions,
            OpStart,
            OpNpcInteraction,
            OpNpcInteractionComplete
        };

        // The native methods through which a dialogue is started, shown,
        // advanced, answered and closed. A Harmony patch on any of them must
        // be a registered patch site. Ordinal order.
        private static readonly string[] WatchedTable =
        {
            BaseGuiHide,
            CornerTalkSay,
            InteractionComponentInteract,
            MenuHideAnyctive,
            MenuOnChosen,
            MenuShowAnswers,
            MenuUpdate,
            OptionOnChosen,
            OptionOnFocused,
            OptionOnUnfocused,
            BubbleDestroy,
            BubbleDoAnimations,
            BubbleShowMessage,
            ButtonOnHover,
            WorldObjectSay
        };

        // One row per path, in path order.
        private static readonly DialogueCoverageRow[] Table =
        {
            // The acting peer decides locally, repairs its one-shot events and
            // only then announces the interaction. The receiver checks that
            // the claimed owner is the sender, not that the sender may start.
            Row(DialoguePath.NpcInteractStart, OpNpcInteraction,
                DialogueInitiatorRule.AnyAdmittedPeer, DialogueInitiatorRule.HostApproved,
                DialogueReceiverCheck.OwnerSenderAndNpcIdentity, DialogueCoverageStatus.Open,
                DialoguePaymentEffect.NoDebit,
                "NpcInteractionSyncPatches.cs#Interact_Prefix",
                "NpcInteractionSyncPatches.cs#OnRemoteNpcInteraction",
                BacklogInteractionCoverage),

            // The only start the host decides. It arbitrates the presentation
            // lane; the client then runs the player-bound script itself and no
            // operation identity or receipt exists, so the row stays partial.
            Row(DialoguePath.NpcDonkeyRequest, OpNpcInteraction,
                DialogueInitiatorRule.HostApproved, DialogueInitiatorRule.HostApproved,
                DialogueReceiverCheck.HostApproval, DialogueCoverageStatus.Partial,
                DialoguePaymentEffect.NoDebit,
                "NpcInteractionSyncPatches.cs#Interact_Prefix",
                "NpcInteractionSyncPatches.cs#TryStartAcceptedClientDonkeyInteraction",
                BacklogInteractionCoverage),

            // Accepted only from the sender of the interaction being observed,
            // for the same NPC, under that sender's current admission.
            Row(DialoguePath.NpcInteractComplete, OpNpcInteractionComplete,
                DialogueInitiatorRule.OwnerOnly, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.OwnerSenderAndNpcIdentity, DialogueCoverageStatus.Enforced,
                DialoguePaymentEffect.NoDebit,
                "NpcInteractionSyncPatches.cs#PublishPendingLocalInteractionCompletion",
                "NpcInteractionSyncPatches.cs#OnRemoteNpcInteractionComplete",
                string.Empty),

            // A start installs or replaces only the authenticated sender's
            // current retained record. Its physical menu is selected locally;
            // the bare frame still cannot distinguish stale same-owner starts.
            Row(DialoguePath.DialogueStartAnnounce, OpStart,
                DialogueInitiatorRule.AnyAdmittedPeer, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.AdmittedActor, DialogueCoverageStatus.Open,
                DialoguePaymentEffect.NoDebit,
                "OnlineDialoguePatches.cs#InteractionComponent_Interact_Postfix",
                "DialogueSync.cs#HandleRemoteDialogueStart",
                BacklogDialogueOwnership),

            // The cutscene owner is the catalogued lobby host or existing
            // initiating player. Observer advances do not transfer the
            // initiator's retained authority.
            Row(DialoguePath.CutsceneSharedOwner, string.Empty,
                DialogueInitiatorRule.OwnerOnly, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Enforced,
                DialoguePaymentEffect.NoDebit,
                "CutsceneSyncPatches.cs#EnsureSharedCutsceneDialogueOwner",
                "DialogueSync.cs#EnsureCutsceneDialogueOwner",
                string.Empty),

            // An advance arriving before a start may bind the sender's own
            // retained record. Admission is per current actor/world lifetime;
            // the local projection is not a global conversation identity.
            Row(DialoguePath.ImplicitSessionFromAdvance, OpAdvance,
                DialogueInitiatorRule.AnyAdmittedPeer, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.AdmittedActor, DialogueCoverageStatus.Open,
                DialoguePaymentEffect.NoDebit,
                "DialogueSync.cs#EnsureDialogueSession",
                string.Empty,
                BacklogDialogueOwnership),

            // Local input is refused only while the player observes a cutscene
            // it has not joined or an NPC interaction of another player. Every
            // participant of a shared cutscene may advance.
            Row(DialoguePath.SpeechAdvanceLocal, OpAdvance,
                DialogueInitiatorRule.ObserverBlocked, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Partial,
                DialoguePaymentEffect.NoDebit,
                "OnlineDialoguePatches.SpeechBubbles.cs#SpeechBubbleGUI_DoAnimations_Postfix",
                "DialogueSync.cs#NotifyDialogueAdvance",
                BacklogDialogueOwnership),

            // The authenticated sender's advance is queued on that sender's
            // retained record. Only the selected record can consume it against
            // its exact controlled bubble; the adapter enters the bubble
            // owner's actor scope before native hide. The frame itself has no
            // dialogue lifetime, so stale same-owner advances remain ambiguous.
            Row(DialoguePath.SpeechAdvanceRemote, OpAdvance,
                DialogueInitiatorRule.AnyAdmittedPeer, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.AdmittedActor, DialogueCoverageStatus.Open,
                DialoguePaymentEffect.NoDebit,
                "DialogueSync.cs#HandleRemoteDialogueAdvance",
                "RetainedDialoguePresentationAdapter.cs#QueueAdvance",
                BacklogDialogueOwnership),

            // The displayed bubble may follow the last advancer for visual
            // anchoring. This does not change the retained dialogue owner or
            // confer choice/payment authority. The cutscene-local UI prefix
            // captures the exact native continuation that owns the bubble.
            Row(DialoguePath.SpeechOwnerAnchor, string.Empty,
                DialogueInitiatorRule.NotApplicable, DialogueInitiatorRule.NotApplicable,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Presentation,
                DialoguePaymentEffect.NoDebit,
                "OnlineDialoguePatches.SpeechBubbles.cs#SpeechBubbleGUI_ShowMessage_Prefix",
                "CutsceneSyncPatches.LocalFlowUi.cs#SpeechBubbleGUI_LocalFlowUi_Prefix",
                string.Empty),

            // The frame is a speaker key and text: no session, no owner and no
            // line sequence. Any admitted peer may send a line. A line that names
            // a player is spoken only as the sender's own avatar. An NPC line that
            // an owned interaction names is refused unless the sender owns it. Any
            // other NPC line is ambient and stays cosmetic, so the rule is partial.
            Row(DialoguePath.AmbientLineRelay, OpBubble,
                DialogueInitiatorRule.AnyAdmittedPeer, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.AdmittedActorAndSpeaker, DialogueCoverageStatus.Partial,
                DialoguePaymentEffect.NoDebit,
                "AmbientSpeechSyncPatches.cs#Postfix",
                "DialogueSync.cs#HandleRemoteSpeechBubble",
                BacklogDialogueOwnership),

            // Published by whoever advanced last or holds the NPC's visual
            // authority, and publishing makes that machine the initiator.
            Row(DialoguePath.OptionsPublish, OpOptions,
                DialogueInitiatorRule.LastAdvancer, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Open,
                DialoguePaymentEffect.NoDebit,
                "OnlineDialoguePatches.cs#MultiAnswerGUI_ShowAnswers_Prefix",
                "DialogueSync.cs#NotifyDialogueOptions",
                BacklogDialogueOwnership),

            // Each admitted sender installs a grant only on that sender's exact
            // retained owner record. The generated menu generation and exact
            // actor/menu grant fence the local projection; it does not replace
            // another owner's record or transfer authority.
            Row(DialoguePath.OptionsInstall, OpOptions,
                DialogueInitiatorRule.OwnerOnly, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.AdmittedActorAndMenuGrant, DialogueCoverageStatus.Enforced,
                DialoguePaymentEffect.NoDebit,
                "DialogueSync.cs#HandleRemoteDialogueOptions",
                "OnlineDialoguePatches.cs#ShowRemoteAnswerPresentation",
                string.Empty),

            // The read-only copy never reaches the native update, so an
            // observer cannot choose on it. Observation is all this stops.
            Row(DialoguePath.ObserverMenuReadOnly, string.Empty,
                DialogueInitiatorRule.ObserverBlocked, DialogueInitiatorRule.ObserverBlocked,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Enforced,
                DialoguePaymentEffect.NoDebit,
                "OnlineDialoguePatches.cs#MultiAnswerGUI_Update_InputGuard",
                string.Empty,
                string.Empty),

            // The right player pays, but on its own machine through the native
            // option, and eligibility is whatever that machine computed. A
            // session receipt (DialoguePaidChoiceLedger) is filed before the
            // debit and marked at the hand-off, so the payment and the branch
            // are one unit there; no wire reservation or receipt exists, which
            // is why the row stays partial.
            Row(DialoguePath.ChoiceLocalOwned, OpChoice,
                DialogueInitiatorRule.OwnerOnly, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Partial,
                DialoguePaymentEffect.OwnerDebit,
                "OnlineDialoguePatches.cs#MultiAnswerGUI_OnChosen_Prefix",
                "DialogueSync.cs#NotifyDialogueChoice",
                BacklogPaidAnswers),

            // A non-owner's click on a remote-owned native menu is refused.
            // The menu's exact owner/generation remains the only local input
            // authority; this refusal does not debit the chooser.
            Row(DialoguePath.ChoiceLocalOnRemoteOwnedMenu, OpChoice,
                DialogueInitiatorRule.OwnerOnly, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Enforced,
                DialoguePaymentEffect.NoDebit,
                "OnlineDialoguePatches.cs#MultiAnswerOptionGUI_OnChosen_InputGuard",
                "DialogueSync.cs#TryClaimLocalChoiceForRemoteMenu",
                string.Empty),

            // The receiver accepts only the exact menu owner's authenticated
            // record, actor and generation. It calls the native callback
            // directly, however, so the option's price/eligibility path is
            // bypassed and remains a paid-answer gap.
            Row(DialoguePath.ChoiceRemoteApplied, OpChoice,
                DialogueInitiatorRule.OwnerOnly, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.AdmittedActorAndMenuGrant, DialogueCoverageStatus.Partial,
                DialoguePaymentEffect.DebitBypassed,
                "DialogueSync.cs#HandleRemoteDialogueChoice",
                "OnlineDialoguePatches.cs#TryApplyRemoteOwnedChoice",
                BacklogPaidAnswers),

            // Held, bounded and expiring, until the matching option list
            // arrives. Nothing is applied here and nobody is charged.
            Row(DialoguePath.ChoiceEarlyCandidate, OpChoice,
                DialogueInitiatorRule.AnyAdmittedPeer, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.AdmittedActor, DialogueCoverageStatus.Open,
                DialoguePaymentEffect.NoDebit,
                "DialogueSync.cs#TryQueuePendingRemoteChoiceCandidate",
                "DialogueSync.cs#TakePendingRemoteChoiceCandidate",
                BacklogDialogueOwnership),

            // The catch-up prefix answers the menu from the buffered choice
            // inside the chooser's scope without showing or charging anything.
            Row(DialoguePath.ChoiceDeferredCutsceneReplay, OpChoice,
                DialogueInitiatorRule.AnyAdmittedPeer, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.AdmittedActorAndMenuGrant, DialogueCoverageStatus.Open,
                DialoguePaymentEffect.DebitBypassed,
                "CutsceneSyncPatches.cs#TryBufferRemoteDialogueChoice",
                "CutsceneSyncPatches.cs#MultiAnswerGUI_ShowAnswers_CatchUpPrefix",
                BacklogPaidAnswers),

            // The same buffer for an NPC interaction that is still out of
            // range; the replay goes through the remote-apply path.
            Row(DialoguePath.ChoiceDeferredNpcReplay, OpChoice,
                DialogueInitiatorRule.AnyAdmittedPeer, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.AdmittedActorAndMenuGrant, DialogueCoverageStatus.Open,
                DialoguePaymentEffect.DebitBypassed,
                "NpcInteractionSyncPatches.cs#TryBufferRemoteDialogueChoice",
                "NpcInteractionSyncPatches.cs#FastForwardBufferedDialogue",
                BacklogPaidAnswers),

            // Sent only by the local last advancer. The frame is a bare index
            // with no menu owner and no generation.
            Row(DialoguePath.HoverPublish, OpHover,
                DialogueInitiatorRule.LastAdvancer, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Partial,
                DialoguePaymentEffect.NoDebit,
                "OnlineDialoguePatches.cs#NotifyLocalAnswerHover",
                "DialogueSync.cs#NotifyDialogueHover",
                BacklogDialogueOwnership),

            // Shown only on the read-only copy that belongs to the sender, so
            // the owner rule holds, but nothing ties the index to a menu
            // generation, so a late hover is not told apart from one meant
            // for the owner's next menu.
            Row(DialoguePath.HoverApply, OpHover,
                DialogueInitiatorRule.OwnerOnly, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.AdmittedActorAndBoundSession, DialogueCoverageStatus.Partial,
                DialoguePaymentEffect.NoDebit,
                "DialogueSync.cs#HandleRemoteDialogueHover",
                "OnlineDialoguePatches.cs#ApplyRemoteAnswerHover",
                BacklogDialogueOwnership),

            // The ordinary send path checks the locally projected owner. For
            // retained dialogue that projection follows the exact selected
            // record; selecting a menu does not transfer record ownership.
            // NotifyAuthoritativeDialogueEnd bypasses this entry check, but
            // has no production caller today.
            Row(DialoguePath.EndLocalOwner, OpEnd,
                DialogueInitiatorRule.OwnerOnly, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Enforced,
                DialoguePaymentEffect.NoDebit,
                "DialogueSync.cs#NotifyDialogueEnd",
                "DialogueSync.cs#BroadcastDialogueEnd",
                string.Empty),

            // The authenticated sender must resolve to its own current
            // retained record before that record is released. DialogueEnd
            // carries no owner-lifetime sequence, so a delayed end from the
            // same owner cannot be distinguished from one for the current
            // dialogue.
            Row(DialoguePath.EndRemote, OpEnd,
                DialogueInitiatorRule.OwnerOnly, DialogueInitiatorRule.OwnerOnly,
                DialogueReceiverCheck.AdmittedActorAndBoundSession, DialogueCoverageStatus.Partial,
                DialoguePaymentEffect.NoDebit,
                "DialogueSync.cs#HandleRemoteDialogueEnd",
                string.Empty,
                BacklogDialogueOwnership),

            // Completion is local lifecycle cleanup, not a player authority
            // decision. The mirrored engine captures its exact originating
            // dialogue record and retires only that record on dispatch. The
            // wire still cannot distinguish delayed same-owner messages.
            Row(DialoguePath.EndMirroredCutscene, string.Empty,
                DialogueInitiatorRule.NotApplicable, DialogueInitiatorRule.NotApplicable,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Partial,
                DialoguePaymentEffect.NoDebit,
                "CutsceneSyncPatches.cs#NotifyMirroredCutsceneDialogueCompletion",
                "DialogueSync.cs#NotifyMirroredLocalCutsceneFinished",
                BacklogDialogueOwnership),

            // Departure is polled. A session whose initiator left after the
            // local player advanced last can keep its flag and its initiator.
            Row(DialoguePath.ActorPrune, string.Empty,
                DialogueInitiatorRule.NotApplicable, DialogueInitiatorRule.NotApplicable,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Partial,
                DialoguePaymentEffect.NoDebit,
                "DialogueSync.cs#PruneStaleRemoteActorBindings",
                "DialogueSync.cs#DropActorBoundDialogueState",
                BacklogDialogueOwnership),

            // The entry of the owner of the installed grant is kept, and a
            // returning peer under a new admission is not fenced by it.
            Row(DialoguePath.PeerForget, string.Empty,
                DialogueInitiatorRule.NotApplicable, DialogueInitiatorRule.NotApplicable,
                DialogueReceiverCheck.NoReceiver, DialogueCoverageStatus.Partial,
                DialoguePaymentEffect.NoDebit,
                "DialogueSync.cs#OnPeerSequencesForgotten",
                "DialogueSync.cs#ForgetPeer",
                BacklogDialogueOwnership),

            Presentation(DialoguePath.ChatCaptureSpeech, "DialoguePatches.cs#CaptureDialogue"),
            Presentation(DialoguePath.ChatCaptureChoice, "DialoguePatches.cs#CapturePlayerChoice"),
            Presentation(DialoguePath.ChatCaptureCornerTalk, "DialoguePatches.cs#CaptureCornerDialogue"),

            // Same-screen co-op has two players on one machine and no peer, so
            // none of these sends anything or touches a peer's session.
            Presentation(DialoguePath.LocalCoopInteractGate,
                "LocalCoopDialogueActivityPatches.cs#InteractionComponent_Interact_Patch.Prefix"),
            Presentation(DialoguePath.LocalCoopAnswerAnchor,
                "LocalCoopDialoguePatches.cs#MultiAnswerGUI_ShowAnswers_Patch.Prefix"),
            Presentation(DialoguePath.LocalCoopSpeechAnchor,
                "LocalCoopDialoguePatches.cs#SpeechBubbleGUI_ShowMessage_Patch.Prefix"),
            Presentation(DialoguePath.LocalCoopSayAnchor,
                "LocalCoopDialoguePatches.cs#WorldGameObject_Say_Patch.Prefix"),
            Presentation(DialoguePath.LocalCoopInteractionRelease,
                "LocalCoopDialoguePatches.cs#BaseGUI_Hide_Patch.Postfix")
        };

        // Every Harmony patch on a watched native method: how the file names
        // the target, how many of its patch methods reach it, the strongest
        // effect among them and whether the file serves dialogue. Ordinal
        // order by target, then by file.
        private static readonly DialoguePatchSite[] PatchSiteTable =
        {
            Site(BaseGuiHide, LocalCoopFile, 1, DialoguePatchEffect.WrapsNative),
            Site(BaseGuiHide, OnlineFile, 1, DialoguePatchEffect.WrapsNative),
            Other(BaseGuiHide, "Patches/Online/Gameplay/SermonQualityRefreshPatches.cs", 1,
                DialoguePatchEffect.WrapsNative),
            Other(BaseGuiHide, "Patches/Online/Gameplay/TavernSettlementPatches.cs", 1,
                DialoguePatchEffect.WrapsNative),
            Other(BaseGuiHide, "Patches/Online/Progression/KnownNpcJournalRefreshPatches.cs", 1,
                DialoguePatchEffect.WrapsNative),
            Other(BaseGuiHide, "Patches/Online/Progression/TechSyncPatches.cs", 1,
                DialoguePatchEffect.WrapsNative),
            Site(CornerTalkSay, ChatFile, 1, DialoguePatchEffect.WrapsNative),

            // The presentation lane's observe-only prefix: it reads the line's
            // key, sprite and voice for a shadow command, applies nothing, and
            // never skips or changes the call. Its hide postfix is on the
            // override CornerTalkGUI.Hide, which is not BaseGUI.Hide.
            Other(CornerTalkSay, "Patches/Online/Progression/PresentationShadowCornerTalkPatches.cs", 1,
                DialoguePatchEffect.WrapsNative),
            Site(InteractionComponentInteract, LocalCoopActivityFile, 2,
                DialoguePatchEffect.MaySkipNative),
            Other(InteractionComponentInteract, "Patches/Online/Cosmetics/WardrobeCustomizationPatches.cs", 1,
                DialoguePatchEffect.WrapsNative),
            Site(InteractionComponentInteract, OnlineFile, 1, DialoguePatchEffect.WrapsNative),
            Other(InteractionComponentInteract,
                "Patches/Online/World/OnlineInteractionActivityPatches.cs", 2,
                DialoguePatchEffect.MaySkipNative),
            Site(MenuHideAnyctive, CutsceneLocalFlowUiFile, 2, DialoguePatchEffect.WrapsNative),
            Site(MenuOnChosen, ChatFile, 1, DialoguePatchEffect.WrapsNative),
            Site(MenuOnChosen, OnlineFile, 3, DialoguePatchEffect.MaySkipNative),
            Site(MenuShowAnswers, LocalCoopFile, 1, DialoguePatchEffect.WrapsNative),
            Site(MenuShowAnswers, OnlineFile, 3, DialoguePatchEffect.MaySkipNative),
            Site(MenuShowAnswers, CutsceneLocalFlowUiFile, 2, DialoguePatchEffect.WrapsNative),
            Site(MenuShowAnswers, CutsceneFile, 1, DialoguePatchEffect.MaySkipNative),
            Site(MenuUpdate, OnlineFile, 1, DialoguePatchEffect.MaySkipNative),
            Site(OptionOnChosen, OnlineFile, 3, DialoguePatchEffect.MaySkipNative),
            Site(OptionOnFocused, OnlineFile, 1, DialoguePatchEffect.MaySkipNative),
            Site(OptionOnUnfocused, OnlineFile, 1, DialoguePatchEffect.MaySkipNative),
            Site(BubbleDestroy, BubblesFile, 2, DialoguePatchEffect.WrapsNative),
            Site(BubbleDestroy, CutsceneLocalFlowUiFile, 2, DialoguePatchEffect.WrapsNative),
            Site(BubbleDoAnimations, BubblesFile, 2, DialoguePatchEffect.MaySkipNative),
            Site(BubbleShowMessage, LocalCoopFile, 1, DialoguePatchEffect.WrapsNative),
            Site(BubbleShowMessage, ChatFile, 1, DialoguePatchEffect.WrapsNative),
            Site(BubbleShowMessage, BubblesFile, 3, DialoguePatchEffect.MaySkipNative),
            Site(BubbleShowMessage, CutsceneLocalFlowUiFile, 2, DialoguePatchEffect.WrapsNative),
            Site(BubbleShowMessage, CutsceneFile, 1, DialoguePatchEffect.MaySkipNative),
            Site(ButtonOnHover, OnlineFile, 1, DialoguePatchEffect.MaySkipNative),
            Site(WorldObjectSay, LocalCoopFile, 1, DialoguePatchEffect.WrapsNative),

            // The only patch here that chooses its target at runtime: it picks
            // the public Say overload with at least seven parameters.
            new DialoguePatchSite(WorldObjectSay, AmbientFile, DialoguePatchBinding.RuntimeTargetMethod, 2,
                DialoguePatchEffect.MaySkipNative, DialoguePatchRole.Dialogue)
        };

        /// <summary>One row per path, in path order.</summary>
        internal static readonly IReadOnlyList<DialogueCoverageRow> Rows = Array.AsReadOnly(Table);

        /// <summary>The names of the opcodes that carry dialogue, in ordinal order.</summary>
        internal static readonly IReadOnlyList<string> DialogueOpcodes = Array.AsReadOnly(OpcodeTable);

        /// <summary>Native methods whose Harmony patches must be registered, in ordinal order.</summary>
        internal static readonly IReadOnlyList<string> WatchedNativeMethods = Array.AsReadOnly(WatchedTable);

        /// <summary>The reviewed Harmony patches on watched native methods.</summary>
        internal static readonly IReadOnlyList<DialoguePatchSite> PatchSites = Array.AsReadOnly(PatchSiteTable);

        /// <summary>The backlog items that may own an unfinished row, in ordinal order.</summary>
        internal static readonly IReadOnlyList<string> BacklogIds = Array.AsReadOnly(BacklogTable);

        /// <summary>
        /// The row of one path. False, with the default row (no path, no
        /// rule), for <see cref="DialoguePath.None"/> and any undeclared value.
        /// </summary>
        internal static bool TryGet(DialoguePath path, out DialogueCoverageRow row)
        {
            int index = (int)path - 1;
            if (index >= 0 && index < Table.Length && Table[index].Path == path)
            {
                row = Table[index];
                return true;
            }

            row = default(DialogueCoverageRow);
            return false;
        }

        /// <summary>
        /// Whether the code of this revision is recorded as applying the
        /// target rule on a path. False for a gap, for a partial row and for
        /// <see cref="DialoguePath.None"/> or any undeclared value: a path
        /// nobody reviewed must never read as settled. A presentation row is
        /// true because there is no rule for it to miss.
        /// </summary>
        internal static bool IsSettled(DialoguePath path)
        {
            DialogueCoverageRow row;
            return TryGet(path, out row) &&
                (row.Status == DialogueCoverageStatus.Enforced ||
                 row.Status == DialogueCoverageStatus.Presentation);
        }

        /// <summary>
        /// Whether an opcode name belongs to the dialogue family by its name
        /// alone. The harness applies this to every member of the opcode enum,
        /// so a new opcode named like a dialogue message needs a row even when
        /// it is declared outside the dialogue block. A name that carries
        /// dialogue under another spelling is not recognized; that limit is
        /// stated, not hidden.
        /// </summary>
        internal static bool IsDialogueOpcodeName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            return name.IndexOf("Dialogue", StringComparison.Ordinal) >= 0 ||
                name.IndexOf("SpeechBubble", StringComparison.Ordinal) >= 0 ||
                name.IndexOf("MultiAnswer", StringComparison.Ordinal) >= 0 ||
                name.StartsWith(OpNpcInteraction, StringComparison.Ordinal);
        }

        /// <summary>
        /// What the given source facts contain that this table does not
        /// cover, and what the table registers that the facts do not contain.
        /// <paramref name="dialogueOpcodes"/> are the dialogue opcode names
        /// read from the opcode enum; <paramref name="foundPatchSites"/> are
        /// the patches on watched native methods found in source (their role
        /// is not compared: a reader of source cannot know it). Entries are
        /// "opcode without a row: X", "opcode not in source: X", "patch not
        /// registered: ...", "patch registered but not in source: ...", in
        /// that order, each group in ordinal order, at most
        /// <see cref="MaxUncoveredEntries"/> in total. Empty means covered. A
        /// missing argument is reported as uncovered, never as clean.
        /// </summary>
        internal static IReadOnlyList<string> FindUncovered(
            IReadOnlyList<string> dialogueOpcodes,
            IReadOnlyList<DialoguePatchSite> foundPatchSites)
        {
            return FindUncovered(Rows, DialogueOpcodes, PatchSites, dialogueOpcodes, foundPatchSites);
        }

        /// <summary>The same comparison over any tables, so each kind of drift can be shown to be reported.</summary>
        internal static IReadOnlyList<string> FindUncovered(
            IReadOnlyList<DialogueCoverageRow> rows,
            IReadOnlyList<string> registeredOpcodes,
            IReadOnlyList<DialoguePatchSite> registeredPatchSites,
            IReadOnlyList<string> dialogueOpcodes,
            IReadOnlyList<DialoguePatchSite> foundPatchSites)
        {
            var uncovered = new List<string>();
            if (rows == null || registeredOpcodes == null || registeredPatchSites == null ||
                dialogueOpcodes == null || foundPatchSites == null)
            {
                uncovered.Add("input missing");
                return uncovered.AsReadOnly();
            }

            var group = new List<string>();
            for (int i = 0; i < dialogueOpcodes.Count; i++)
            {
                string opcode = dialogueOpcodes[i] ?? string.Empty;
                if (!Contains(registeredOpcodes, opcode) || CountRows(rows, opcode) == 0)
                    group.Add("opcode without a row: " + opcode);
            }

            Append(uncovered, group);
            for (int i = 0; i < registeredOpcodes.Count; i++)
            {
                if (!Contains(dialogueOpcodes, registeredOpcodes[i]))
                    group.Add("opcode not in source: " + registeredOpcodes[i]);
            }

            Append(uncovered, group);
            for (int i = 0; i < foundPatchSites.Count; i++)
            {
                if (!ContainsSite(registeredPatchSites, foundPatchSites[i]))
                    group.Add("patch not registered: " + DescribeSite(foundPatchSites[i]));
            }

            Append(uncovered, group);
            for (int i = 0; i < registeredPatchSites.Count; i++)
            {
                if (!ContainsSite(foundPatchSites, registeredPatchSites[i]))
                    group.Add("patch registered but not in source: " + DescribeSite(registeredPatchSites[i]));
            }

            Append(uncovered, group);
            return uncovered.AsReadOnly();
        }

        /// <summary>
        /// Checks the built-in tables against the contract. The message is
        /// empty on success and otherwise starts with the fault's name.
        /// </summary>
        internal static bool Validate(out string firstViolation)
        {
            DialogueCoverageFault fault;
            string detail;
            if (ValidateTables(Rows, DialogueOpcodes, WatchedNativeMethods, PatchSites, BacklogIds,
                    out fault, out detail))
            {
                firstViolation = string.Empty;
                return true;
            }

            firstViolation = fault + ": " + detail;
            return false;
        }

        /// <summary>
        /// The contract itself, over any tables, so each rule can be shown to
        /// reject a table that breaks it. It reports the first fault only.
        /// </summary>
        internal static bool ValidateTables(
            IReadOnlyList<DialogueCoverageRow> rows,
            IReadOnlyList<string> opcodes,
            IReadOnlyList<string> watchedMethods,
            IReadOnlyList<DialoguePatchSite> patchSites,
            IReadOnlyList<string> backlogIds,
            out DialogueCoverageFault fault,
            out string detail)
        {
            if (rows == null || opcodes == null || watchedMethods == null || patchSites == null ||
                backlogIds == null)
            {
                return Fail(DialogueCoverageFault.TableMissing, "table", out fault, out detail);
            }

            for (int i = 0; i < opcodes.Count; i++)
            {
                string opcode = opcodes[i];
                if (opcode == null || !IsIdentifier(opcode, 0, opcode.Length) ||
                    (i > 0 && string.CompareOrdinal(opcodes[i - 1], opcode) >= 0))
                {
                    return Fail(DialogueCoverageFault.OpcodeTableInvalid, "opcode " + i, out fault, out detail);
                }
            }

            for (int i = 0; i < watchedMethods.Count; i++)
            {
                if (!IsNativeMethodName(watchedMethods[i]) ||
                    (i > 0 && string.CompareOrdinal(watchedMethods[i - 1], watchedMethods[i]) >= 0))
                {
                    return Fail(DialogueCoverageFault.WatchedMethodInvalid, "watched method " + i,
                        out fault, out detail);
                }
            }

            int declaredPaths = 0;
            foreach (DialoguePath declared in Enum.GetValues(typeof(DialoguePath)))
            {
                if (declared != DialoguePath.None)
                    declaredPaths++;
            }

            if (rows.Count != declaredPaths)
            {
                return Fail(DialogueCoverageFault.RowCountMismatch,
                    rows.Count + " rows for " + declaredPaths + " paths", out fault, out detail);
            }

            var sitePairs = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < rows.Count; i++)
            {
                DialogueCoverageRow row = rows[i];
                if ((int)row.Path != i + 1 || !Enum.IsDefined(typeof(DialoguePath), row.Path))
                    return Fail(DialogueCoverageFault.RowOutOfOrder, "row " + i, out fault, out detail);

                DialogueCoverageFault rowFault = ValidateRow(row, opcodes, backlogIds, sitePairs);
                if (rowFault != DialogueCoverageFault.None)
                    return Fail(rowFault, row.Path.ToString(), out fault, out detail);
            }

            for (int i = 0; i < opcodes.Count; i++)
            {
                if (CountRows(rows, opcodes[i]) == 0)
                    return Fail(DialogueCoverageFault.OpcodeUncovered, opcodes[i], out fault, out detail);
            }

            for (int i = 0; i < backlogIds.Count; i++)
            {
                bool used = false;
                for (int r = 0; r < rows.Count && !used; r++)
                    used = string.Equals(rows[r].BacklogId, backlogIds[i], StringComparison.Ordinal);
                if (!used)
                    return Fail(DialogueCoverageFault.BacklogIdUnused, "backlog " + i, out fault, out detail);
            }

            for (int i = 0; i < patchSites.Count; i++)
            {
                DialoguePatchSite site = patchSites[i];
                if (!IsNativeMethodName(site.NativeTarget) ||
                    !Contains(watchedMethods, site.NativeTarget) ||
                    !IsPatchFile(site.PatchFile) ||
                    (site.Binding != DialoguePatchBinding.Attribute &&
                     site.Binding != DialoguePatchBinding.RuntimeTargetMethod) ||
                    site.PatchMethods < 1 || site.PatchMethods > MaxPatchMethodsPerSite ||
                    !IsDeclaredEffect(site.Effect) ||
                    (site.Role != DialoguePatchRole.Dialogue && site.Role != DialoguePatchRole.OtherFeature))
                {
                    return Fail(DialogueCoverageFault.PatchSiteInvalid, "patch site " + i, out fault, out detail);
                }

                if (i > 0 && ComparePatchSites(patchSites[i - 1], site) >= 0)
                {
                    return Fail(DialogueCoverageFault.PatchSiteOutOfOrder, "patch site " + i,
                        out fault, out detail);
                }

                if ((site.Role == DialoguePatchRole.Dialogue) != NamedByARow(rows, site.PatchFile))
                {
                    return Fail(DialogueCoverageFault.PatchSiteRoleMismatch, "patch site " + i,
                        out fault, out detail);
                }
            }

            fault = DialogueCoverageFault.None;
            detail = string.Empty;
            return true;
        }

        /// <summary>
        /// One startup-style line with the size of every class of row, so a
        /// log shows how much of the dialogue path is still open.
        /// </summary>
        internal static string DescribeCoverage()
        {
            int enforced = 0;
            int partial = 0;
            int open = 0;
            int presentation = 0;
            int anyPeer = 0;
            int paymentGaps = 0;
            for (int i = 0; i < Table.Length; i++)
            {
                DialogueCoverageRow row = Table[i];
                switch (row.Status)
                {
                    case DialogueCoverageStatus.Enforced:
                        enforced++;
                        break;
                    case DialogueCoverageStatus.Partial:
                        partial++;
                        break;
                    case DialogueCoverageStatus.Open:
                        open++;
                        break;
                    case DialogueCoverageStatus.Presentation:
                        presentation++;
                        break;
                }

                if (row.RuleToday == DialogueInitiatorRule.AnyAdmittedPeer)
                    anyPeer++;
                if (row.Payment != DialoguePaymentEffect.NoDebit)
                {
                    paymentGaps++;
                }
            }

            int patchMethods = 0;
            for (int i = 0; i < PatchSiteTable.Length; i++)
                patchMethods += PatchSiteTable[i].PatchMethods;

            return "paths=" + Table.Length +
                " enforced=" + enforced +
                " partial=" + partial +
                " open=" + open +
                " presentation=" + presentation +
                " any_admitted_peer=" + anyPeer +
                " payment_gaps=" + paymentGaps +
                " opcodes=" + OpcodeTable.Length +
                " watched_methods=" + WatchedTable.Length +
                " patch_sites=" + PatchSiteTable.Length +
                " patch_methods=" + patchMethods;
        }

        /// <summary>
        /// Whether text has the form of a row site: a file name ending in
        /// <c>.cs</c>, a hash, and a method name optionally preceded by the
        /// nested class that declares it.
        /// </summary>
        internal static bool IsSite(string value)
        {
            if (string.IsNullOrEmpty(value))
                return false;
            int hash = value.IndexOf('#');
            if (hash <= 3 || value.IndexOf('#', hash + 1) >= 0 ||
                string.CompareOrdinal(value, hash - 3, ".cs", 0, 3) != 0)
            {
                return false;
            }

            // The file part is a bare name: dots are allowed between
            // identifier segments (a partial class file), separators are not.
            int segment = 0;
            for (int i = 0; i <= hash - 3; i++)
            {
                if (i == hash - 3 || value[i] == '.')
                {
                    if (!IsIdentifier(value, segment, i - segment))
                        return false;
                    segment = i + 1;
                }
            }

            int member = hash + 1;
            int dot = value.IndexOf('.', member);
            if (dot < 0)
                return IsIdentifier(value, member, value.Length - member);
            return value.IndexOf('.', dot + 1) < 0 &&
                IsIdentifier(value, member, dot - member) &&
                IsIdentifier(value, dot + 1, value.Length - dot - 1);
        }

        private static DialogueCoverageFault ValidateRow(
            DialogueCoverageRow row,
            IReadOnlyList<string> opcodes,
            IReadOnlyList<string> backlogIds,
            HashSet<string> sitePairs)
        {
            if (!IsSite(row.EntrySite))
                return DialogueCoverageFault.EntrySiteMalformed;
            if (row.HandlerSite.Length != 0 &&
                (!IsSite(row.HandlerSite) ||
                 string.Equals(row.HandlerSite, row.EntrySite, StringComparison.Ordinal)))
            {
                return DialogueCoverageFault.HandlerSiteMalformed;
            }

            if (!sitePairs.Add(row.EntrySite + "\n" + row.HandlerSite))
                return DialogueCoverageFault.SitePairDuplicate;
            if (row.Opcode.Length != 0 && !Contains(opcodes, row.Opcode))
                return DialogueCoverageFault.OpcodeUnknown;
            if (!IsDeclaredRule(row.RuleToday))
                return DialogueCoverageFault.RuleUnknown;
            if (!IsDeclaredRule(row.TargetRule))
                return DialogueCoverageFault.TargetRuleUnknown;
            if (row.TargetRule == DialogueInitiatorRule.AnyAdmittedPeer)
                return DialogueCoverageFault.TargetIsNoRestriction;
            if ((row.RuleToday == DialogueInitiatorRule.NotApplicable) !=
                (row.TargetRule == DialogueInitiatorRule.NotApplicable))
            {
                return DialogueCoverageFault.RuleApplicabilityMismatch;
            }

            if (!IsDeclaredReceiverCheck(row.ReceiverCheck))
                return DialogueCoverageFault.ReceiverCheckUnknown;
            if (row.ReceiverCheck != DialogueReceiverCheck.NoReceiver && row.Opcode.Length == 0)
                return DialogueCoverageFault.ReceiverWithoutOpcode;
            if ((row.RuleToday == DialogueInitiatorRule.HostApproved) !=
                (row.ReceiverCheck == DialogueReceiverCheck.HostApproval))
            {
                return DialogueCoverageFault.HostApprovalMismatch;
            }

            if (row.Status != DialogueCoverageStatus.Enforced &&
                row.Status != DialogueCoverageStatus.Partial &&
                row.Status != DialogueCoverageStatus.Open &&
                row.Status != DialogueCoverageStatus.Presentation)
            {
                return DialogueCoverageFault.StatusUnknown;
            }

            if (!IsDeclaredPayment(row.Payment))
                return DialogueCoverageFault.PaymentUnknown;

            if (row.Status == DialogueCoverageStatus.Presentation)
            {
                return row.Opcode.Length == 0 &&
                    row.RuleToday == DialogueInitiatorRule.NotApplicable &&
                    row.ReceiverCheck == DialogueReceiverCheck.NoReceiver &&
                    row.Payment == DialoguePaymentEffect.NoDebit &&
                    row.BacklogId.Length == 0
                    ? DialogueCoverageFault.None
                    : DialogueCoverageFault.PresentationCarriesAuthority;
            }

            if (row.Status == DialogueCoverageStatus.Enforced &&
                (row.RuleToday != row.TargetRule || row.RuleToday == DialogueInitiatorRule.NotApplicable))
            {
                return DialogueCoverageFault.EnforcedWithoutRule;
            }

            if (row.Status == DialogueCoverageStatus.Open && row.RuleToday == row.TargetRule)
                return DialogueCoverageFault.OpenWithoutGap;

            bool backlogExpected = row.Status != DialogueCoverageStatus.Enforced;
            if (backlogExpected != (row.BacklogId.Length != 0) ||
                (backlogExpected && !Contains(backlogIds, row.BacklogId)))
            {
                return DialogueCoverageFault.BacklogIdInvalid;
            }

            if (row.Payment != DialoguePaymentEffect.NoDebit)
            {
                if (!string.Equals(row.Opcode, OpChoice, StringComparison.Ordinal))
                    return DialogueCoverageFault.PaymentWithoutChoice;
                if (row.Status == DialogueCoverageStatus.Enforced)
                    return DialogueCoverageFault.PaymentDeclaredEnforced;
                if ((row.Payment == DialoguePaymentEffect.ChooserLocalDebit &&
                     row.Status != DialogueCoverageStatus.Open) ||
                    (row.Payment == DialoguePaymentEffect.DebitBypassed &&
                     row.Status != DialogueCoverageStatus.Open &&
                     (row.Status != DialogueCoverageStatus.Partial ||
                      row.RuleToday != DialogueInitiatorRule.OwnerOnly)))
                {
                    return DialogueCoverageFault.PaymentGapNotOpen;
                }
            }

            return DialogueCoverageFault.None;
        }

        private static DialogueCoverageRow Row(
            DialoguePath path,
            string opcode,
            DialogueInitiatorRule ruleToday,
            DialogueInitiatorRule targetRule,
            DialogueReceiverCheck receiverCheck,
            DialogueCoverageStatus status,
            DialoguePaymentEffect payment,
            string entrySite,
            string handlerSite,
            string backlogId)
        {
            return new DialogueCoverageRow(
                path, opcode, ruleToday, targetRule, receiverCheck, status, payment, entrySite, handlerSite,
                backlogId);
        }

        private static DialogueCoverageRow Presentation(DialoguePath path, string entrySite)
        {
            return new DialogueCoverageRow(
                path,
                string.Empty,
                DialogueInitiatorRule.NotApplicable,
                DialogueInitiatorRule.NotApplicable,
                DialogueReceiverCheck.NoReceiver,
                DialogueCoverageStatus.Presentation,
                DialoguePaymentEffect.NoDebit,
                entrySite,
                string.Empty,
                string.Empty);
        }

        private static DialoguePatchSite Site(
            string nativeTarget,
            string patchFile,
            int patchMethods,
            DialoguePatchEffect effect)
        {
            return new DialoguePatchSite(nativeTarget, patchFile, DialoguePatchBinding.Attribute, patchMethods,
                effect, DialoguePatchRole.Dialogue);
        }

        private static DialoguePatchSite Other(
            string nativeTarget,
            string patchFile,
            int patchMethods,
            DialoguePatchEffect effect)
        {
            return new DialoguePatchSite(nativeTarget, patchFile, DialoguePatchBinding.Attribute, patchMethods,
                effect, DialoguePatchRole.OtherFeature);
        }

        private static bool Fail(
            DialogueCoverageFault value,
            string where,
            out DialogueCoverageFault fault,
            out string detail)
        {
            fault = value;
            detail = where;
            return false;
        }

        private static void Append(List<string> uncovered, List<string> group)
        {
            group.Sort(StringComparer.Ordinal);
            for (int i = 0; i < group.Count && uncovered.Count < MaxUncoveredEntries; i++)
                uncovered.Add(group[i]);
            group.Clear();
        }

        private static string DescribeSite(DialoguePatchSite site)
        {
            return site.NativeTarget + " -> " + site.PatchFile + " (" + site.Binding + ", " +
                site.PatchMethods + ", " + site.Effect + ")";
        }

        // Role is left out on purpose: source can show that a patch exists,
        // not which feature it serves.
        private static bool ContainsSite(IReadOnlyList<DialoguePatchSite> sites, DialoguePatchSite wanted)
        {
            for (int i = 0; i < sites.Count; i++)
            {
                DialoguePatchSite site = sites[i];
                if (string.Equals(site.NativeTarget, wanted.NativeTarget, StringComparison.Ordinal) &&
                    string.Equals(site.PatchFile, wanted.PatchFile, StringComparison.Ordinal) &&
                    site.Binding == wanted.Binding &&
                    site.PatchMethods == wanted.PatchMethods &&
                    site.Effect == wanted.Effect)
                {
                    return true;
                }
            }

            return false;
        }

        private static int CountRows(IReadOnlyList<DialogueCoverageRow> rows, string opcode)
        {
            int count = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                if (string.Equals(rows[i].Opcode, opcode, StringComparison.Ordinal))
                    count++;
            }

            return count;
        }

        // A row names a file by its bare name, a patch site by its path.
        private static bool NamedByARow(IReadOnlyList<DialogueCoverageRow> rows, string patchFile)
        {
            string name = patchFile.Substring(patchFile.LastIndexOf('/') + 1) + "#";
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].EntrySite.StartsWith(name, StringComparison.Ordinal) ||
                    rows[i].HandlerSite.StartsWith(name, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsDeclaredRule(DialogueInitiatorRule rule)
        {
            switch (rule)
            {
                case DialogueInitiatorRule.OwnerOnly:
                case DialogueInitiatorRule.LastAdvancer:
                case DialogueInitiatorRule.AnyAdmittedPeer:
                case DialogueInitiatorRule.ObserverBlocked:
                case DialogueInitiatorRule.HostApproved:
                case DialogueInitiatorRule.NotApplicable:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsDeclaredReceiverCheck(DialogueReceiverCheck check)
        {
            switch (check)
            {
                case DialogueReceiverCheck.NoReceiver:
                case DialogueReceiverCheck.AdmittedActor:
                case DialogueReceiverCheck.AdmittedActorAndBoundSession:
                case DialogueReceiverCheck.AdmittedActorAndMenuGrant:
                case DialogueReceiverCheck.AdmittedActorAndSpeaker:
                case DialogueReceiverCheck.OwnerSenderAndNpcIdentity:
                case DialogueReceiverCheck.HostApproval:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsDeclaredPayment(DialoguePaymentEffect payment)
        {
            switch (payment)
            {
                case DialoguePaymentEffect.NoDebit:
                case DialoguePaymentEffect.ChooserLocalDebit:
                case DialoguePaymentEffect.OwnerDebit:
                case DialoguePaymentEffect.DebitBypassed:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsDeclaredEffect(DialoguePatchEffect effect)
        {
            return effect == DialoguePatchEffect.WrapsNative ||
                effect == DialoguePatchEffect.MaySkipNative ||
                effect == DialoguePatchEffect.RewritesNative;
        }

        private static int ComparePatchSites(DialoguePatchSite left, DialoguePatchSite right)
        {
            int byTarget = string.CompareOrdinal(left.NativeTarget, right.NativeTarget);
            return byTarget != 0 ? byTarget : string.CompareOrdinal(left.PatchFile, right.PatchFile);
        }

        private static bool Contains(IReadOnlyList<string> values, string value)
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (string.Equals(values[i], value, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private static bool IsNativeMethodName(string value)
        {
            if (string.IsNullOrEmpty(value))
                return false;
            int dot = value.IndexOf('.');
            return dot > 0 &&
                value.IndexOf('.', dot + 1) < 0 &&
                IsIdentifier(value, 0, dot) &&
                IsIdentifier(value, dot + 1, value.Length - dot - 1);
        }

        private static bool IsIdentifier(string value, int offset, int length)
        {
            if (value == null || length <= 0 || length > MaxIdentifierLength)
                return false;
            for (int i = offset; i < offset + length; i++)
            {
                char c = value[i];
                bool letter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
                bool digit = c >= '0' && c <= '9';
                if (!letter && !(digit && i > offset))
                    return false;
            }

            return true;
        }

        private static bool IsPatchFile(string value)
        {
            if (string.IsNullOrEmpty(value) ||
                value.Length > MaxPatchFileLength ||
                !value.EndsWith(".cs", StringComparison.Ordinal) ||
                value.IndexOf("..", StringComparison.Ordinal) >= 0 ||
                value.IndexOf("//", StringComparison.Ordinal) >= 0)
            {
                return false;
            }

            char first = value[0];
            if (!((first >= 'A' && first <= 'Z') || (first >= 'a' && first <= 'z')))
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool allowed = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.' || c == '/';
                if (!allowed)
                    return false;
            }

            return true;
        }
    }
}
