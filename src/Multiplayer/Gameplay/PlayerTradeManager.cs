using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Host-coordinated player trading. Items and money leave the local player's
    /// inventory as soon as they enter the offer and remain in a private escrow
    /// until the trade commits or is cancelled.
    /// </summary>
    public sealed partial class PlayerTradeManager : MonoBehaviour
    {
        private sealed class HostTrade
        {
            public ActorOperationSessionBinding Binding;
            public ulong SessionId;
            public CSteamID Inviter;
            public CSteamID Invitee;
            public int InviterRevision;
            public int InviteeRevision;
            public List<string> InviterOffer = new List<string>();
            public List<string> InviteeOffer = new List<string>();
            public int InviterMoneyOfferBronze;
            public int InviteeMoneyOfferBronze;
            public string InviterInventoryJson = string.Empty;
            public string InviteeInventoryJson = string.Empty;
            public byte InviterProtocolVersion;
            public byte InviteeProtocolVersion;
            public bool MoneyTradingEnabled;
            public PlayerTradeReadinessHost Readiness;
            public bool Begun;
            public PlayerTradeCommitSnapshot CommitSnapshot;
            public bool Committed => CommitSnapshot != null;
            public bool InviterCommitAck;
            public bool InviteeCommitAck;
            public float NextCommitSendAt;
            public float LastActivityAt;
        }

        private sealed class LocalTradeCommit
        {
            public readonly PlayerTradeCommitReceipt Receipt;
            public readonly CharacterHandleContinuation Actor;
            public readonly ActorOperationSessionBinding Binding;
            public readonly CampaignOperationBinding AdmittedHead;

            public LocalTradeCommit(
                PlayerTradeCommitReceipt receipt, CharacterHandleContinuation actor,
                ActorOperationSessionBinding binding, CampaignOperationBinding admittedHead)
            {
                Receipt = receipt;
                Actor = actor;
                Binding = binding;
                AdmittedHead = admittedHead;
            }
        }

        // A trade whose escrow was kept (returned to its owner) because the host's
        // decision was unknown. Only its gate can accept one late host decision, and a
        // commit then delivers the partner's items to the owner's own character.
        private sealed class KeptTrade
        {
            public readonly PlayerTradeCancellationGate Gate;
            public readonly CharacterHandleContinuation Actor;
            public readonly ActorOperationSessionBinding Binding;
            public readonly Item CharacterRoot;
            public readonly int Revision;
            public readonly bool MoneyTradingEnabled;
            public readonly string PartnerName;
            public readonly CampaignOperationBinding AdmittedHead;

            public KeptTrade(
                PlayerTradeCancellationGate gate, CharacterHandleContinuation actor,
                ActorOperationSessionBinding binding, Item characterRoot, int revision,
                bool moneyTradingEnabled, string partnerName, CampaignOperationBinding admittedHead)
            {
                Gate = gate;
                Actor = actor;
                Binding = binding;
                CharacterRoot = characterRoot;
                Revision = revision;
                MoneyTradingEnabled = moneyTradingEnabled;
                PartnerName = partnerName;
                AdmittedHead = admittedHead;
            }
        }

        // A committed delivery whose grant to its owner did not finish, held for a
        // bounded retry. The ledger says what was already granted; the escrow to
        // consume is the active trade's outgoing escrow (null for a late delivery,
        // whose escrow is already back with its owner).
        private sealed class HeldDelivery
        {
            public readonly LocalTradeCommit Committed;
            public readonly PlayerTradeCommitProgress Progress;
            public readonly int IncomingMoneyBronze;
            public readonly string PartnerName;
            public readonly Item CharacterRoot;
            public readonly Item EscrowToConsume;
            public readonly KeptTrade Kept;
            public readonly PlayerTradeRetryClock Clock;
            public bool Parked;

            public HeldDelivery(
                LocalTradeCommit committed, PlayerTradeCommitProgress progress,
                int incomingMoneyBronze, string partnerName, Item characterRoot,
                Item escrowToConsume, KeptTrade kept, PlayerTradeRetryClock clock)
            {
                Committed = committed;
                Progress = progress;
                IncomingMoneyBronze = incomingMoneyBronze;
                PartnerName = partnerName;
                CharacterRoot = characterRoot;
                EscrowToConsume = escrowToConsume;
                Kept = kept;
                Clock = clock;
            }
        }

        // A refund whose one-shot permission was consumed and did not finish; what is
        // still in escrow stays owed to the owner for a bounded retry.
        private sealed class HeldRefund
        {
            public readonly string Boundary;
            public readonly PlayerTradeRetryClock Clock;
            // The trade session the held escrow belongs to. The save hold ends with that session.
            public readonly ActorOperationSessionBinding Binding;
            public bool Parked;

            public HeldRefund(string boundary, PlayerTradeRetryClock clock, ActorOperationSessionBinding binding)
            {
                Boundary = boundary;
                Clock = clock;
                Binding = binding;
            }
        }

        private const float InteractionDistance = 112f;
        private const float ActiveTradeDistance = 224f;
        private const float InviteTimeoutSeconds = 30f;
        private const float ActiveTimeoutSeconds = 180f;
        private const float TradeNoticeSeconds = 2f;
        private const int MaximumKeptTrades = 32;
        private const int MaximumLateDeliveries = 8;
        private const int OfferSlots = 6;
        private const int MaxItemJsonLength = 128 * 1024;
        private const int MaxOfferJsonLength = 384 * 1024;
        private const int MaxInventoryJsonLength = 256 * 1024;
        private const int MaxMoneyOfferBronze = 999999999;
        private const byte TradeProtocolVersion = 7;
        private const byte MoneyTradingProtocolVersion = 2;

        private static readonly FieldInfo PlayerField = AccessTools.Field(typeof(VendorGUI), "_player");
        private static readonly FieldInfo VendorField = AccessTools.Field(typeof(VendorGUI), "_vendor");
        private static readonly FieldInfo VendorRealField = AccessTools.Field(typeof(VendorGUI), "_vendor_real");
        private static readonly FieldInfo PlayerOfferField = AccessTools.Field(typeof(VendorGUI), "_player_offer");
        private static readonly FieldInfo VendorOfferField = AccessTools.Field(typeof(VendorGUI), "_vendor_offer");
        private static readonly FieldInfo SelectedPanelField = AccessTools.Field(typeof(VendorGUI), "_selected_panel");
        private static readonly FieldInfo SelectedWidgetField = AccessTools.Field(typeof(VendorGUI), "_selected_widget");
        private static readonly FieldInfo SelectedItemGuiField = AccessTools.Field(typeof(VendorGUI), "_selected_item_gui");
        private static readonly FieldInfo SelectedItemField = AccessTools.Field(typeof(VendorGUI), "_selected_item");
        private static readonly FieldInfo VendorObjectField = AccessTools.Field(typeof(VendorGUI), "_vendor_obj");
        private static readonly FieldInfo EnableTimeAfterCloseField = AccessTools.Field(typeof(VendorGUI), "_enable_time_after_close");
        private static readonly FieldInfo ItemCountItemGuiField = AccessTools.Field(typeof(ItemCountGUI), "_item_gui");
        private static readonly FieldInfo ItemCountSliderField = AccessTools.Field(typeof(ItemCountGUI), "_slider");
        private static readonly FieldInfo ProgressBarBackgroundField = AccessTools.Field(typeof(UIProgressBar), "mBG");
        private static readonly FieldInfo NavigationFocusField = AccessTools.Field(typeof(GamepadNavigationItem), "_on_focus");
        private static readonly FieldInfo NavigationUnfocusField = AccessTools.Field(typeof(GamepadNavigationItem), "_on_unfocus");
        private static readonly FieldInfo NavigationPressedField = AccessTools.Field(typeof(GamepadNavigationItem), "_on_pressed");

        private static PlayerTradeManager instance;
        public static PlayerTradeManager Instance => instance;

        private readonly Dictionary<ulong, HostTrade> hostTrades = new Dictionary<ulong, HostTrade>();
        private readonly List<ulong> expiredHostTrades = new List<ulong>();
        private readonly List<HostTrade> hostTradeTickSnapshot = new List<HostTrade>();
        private readonly Dictionary<ulong, LocalTradeCommit> localCommitReceipts =
            new Dictionary<ulong, LocalTradeCommit>();
        private PlayerTradeCommitReceipt localCommitReceipt;
        private readonly Dictionary<ulong, KeptTrade> keptTrades = new Dictionary<ulong, KeptTrade>();
        private readonly List<HeldDelivery> lateDeliveries = new List<HeldDelivery>();
        private HeldRefund localHeldRefund;
        private HeldDelivery localHeldDelivery;
        private bool settlementInFlight;
        private PlayerTradeTerminalHistory hostTradeHistory;
        private PlayerTradeInvitationHistory localTradeHistory;
        private ActorOperationSessionBinding hostTradeHistoryBinding;
        private ActorOperationSessionBinding localTradeHistoryBinding;
        private ActorOperationSessionBinding localTradeSessionBinding;
        // The campaign head this client admitted when the trade began (the client's own
        // view, never on the wire). Null when no typed campaign was bound at begin.
        private CampaignOperationBinding localAdmittedHead;

        private ulong localSessionId;
        private CSteamID localPartner = CSteamID.Nil;
        private CharacterHandleContinuation localCharacterActor;
        private Item localCharacterRoot;
        private readonly HashSet<string> reportedCharacterBindingFailures =
            new HashSet<string>();
        private bool incomingInviteVisible;
        // The inviter's waiting window (OpenOutgoingInviteWindow), and the text
        // it showed, so only that window is closed.
        private bool outgoingInviteVisible;
        private string outgoingInviteLabel;
        private bool tradeBegun;
        private bool localEscrowQuarantined;
        // The trade session the quarantined escrow belongs to (see LocalTradeItemsHeld).
        private ActorOperationSessionBinding localQuarantineBinding;
        private PlayerTradeCancellationGate localCancellation;
        private float localCancellationRequestedAt;
        private bool localCancellationRerequested;
        private string localCancellationReason = string.Empty;
        private float tradeNoticeAt = -TradeNoticeSeconds;
        private PlayerTradeReadinessGate localReadiness;
        private bool localReady => localReadiness?.IsReady == true;
        private bool remoteReady => localReadiness?.PartnerReady == true;
        private int localRevision;
        private int remoteRevision;
        private bool CanEditLocalOffer =>
            localCancellation?.CanEdit == true &&
            localReadiness?.CanEdit == true && localRevision < int.MaxValue;
        private int localMoneyOfferBronze;
        private int remoteMoneyOfferBronze;
        private bool moneyTradingEnabled;
        private float localSessionLastActivityAt;
        private MultiInventory localInventory;
        private Item remoteInventoryRoot;
        private Item localOfferRoot;
        private Item remoteOfferRoot;
        private MultiInventory remoteInventory;
        private MultiInventory localOfferInventory;
        private MultiInventory remoteOfferInventory;
        private VendorGUI tradeGui;
        private bool closingTradeGui;
        private bool committingTrade;
        private GameObject moneyTradeHitbox;
        private UILabel moneyTradeLabel;
        private Color moneyLabelNormalColor;
        private BoxCollider2D moneyTradeCollider;
        private bool ownsMoneyTradeCollider;
        private bool moneyTradeColliderWasEnabled;
        private bool moneyTradeColliderWasTrigger;
        private Vector2 moneyTradeColliderOriginalSize;
        private Vector2 moneyTradeColliderOriginalOffset;
        private UIEventListener moneyTradeListener;
        private UIEventListener.BoolDelegate moneyTradeHoverHandler;
        private UIEventListener.VoidDelegate moneyTradeClickHandler;
        private bool ownsMoneyTradeListener;
        private GamepadNavigationItem moneyTradeNavigation;
        private bool ownsMoneyTradeNavigation;
        private PanelAutoScroll moneyTradeAutoScroll;
        private bool ownsMoneyTradeAutoScroll;
        private object moneyTradeOriginalFocusCallback;
        private object moneyTradeOriginalUnfocusCallback;
        private object moneyTradeOriginalPressedCallback;
        private UIWidget localTradeReadyFrame;
        private UIWidget remoteTradeReadyFrame;
        private Color localTradeReadyFrameOriginalColor;
        private Color remoteTradeReadyFrameOriginalColor;
        private bool tradeReadyFrameLookupAttempted;
        private UILabel tradeOfferMoneyLabel;
        private UILabel.Overflow tradeOfferMoneyOriginalOverflow;
        private UI2DSprite moneyPickerIcon;
        private int moneyPickerIconOriginalWidth;
        private int moneyPickerIconOriginalHeight;
        private SmartSlider moneyPickerSlider;
        private bool moneyPickerSliderOriginalAutoSteps;
        private UISlider moneyPickerTrack;
        private UIInput moneyPickerInput;
        private int moneyPickerInputOriginalCharacterLimit;
        private UIInput.Validation moneyPickerInputOriginalValidation;
        private BoxCollider2D moneyPickerExpandedCollider;
        private UILabel moneyPickerMinCounter;
        private UILabel moneyPickerMaxCounter;
        private string moneyPickerMinCounterOriginalText;
        private string moneyPickerMaxCounterOriginalText;

        private WorldGameObject promptTarget;
        private CSteamID promptTargetSteamId = CSteamID.Nil;
        private bool promptWasForGamepad;

        public bool IsLocalBusy => localSessionId != 0 || incomingInviteVisible || tradeGui != null;
        internal bool IsTradeInProgress => tradeBegun;

        private bool IsHost => OnlineCoopManager.Instance?.IsHost == true;

        private void Awake()
        {
            if (instance != null && instance != this)
            {
                Destroy(gameObject);
                return;
            }

            instance = this;
            DontDestroyOnLoad(gameObject);
            RegisterTradeAskPreparer();
            BindTradeOverflowMatcher();
        }

        private void OnDestroy()
        {
            UnregisterTradeAskPreparer();
            if (instance == this)
            {
                instance = null;
                CombatSync.BindTradeOverflowMatcher(null);
            }
        }

        private void Update()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                OnlineCoopManager online = OnlineCoopManager.Instance;
                if (online == null || !online.IsOnlineCoopEnabled || !MainGame.game_started)
                {
                    ClearInteractionPrompt();
                    return;
                }
    
                float now = Time.realtimeSinceStartup;
                if (IsHost)
                    TickHostTrades(now);
                RunLateDeliveryRetries(now);
    
                if (localSessionId != 0)
                {
                    if (localEscrowQuarantined)
                        return;
                    if (localHeldRefund != null || localHeldDelivery != null)
                    {
                        RunLocalRetry(now);
                        return;
                    }
                    if (localCancellation?.IsPending == true)
                    {
                        ResolvePendingCancellationWait(now);
                        return;
                    }
                    float timeout = tradeBegun ? ActiveTimeoutSeconds : InviteTimeoutSeconds;
                    if (now - localSessionLastActivityAt > timeout)
                        CancelLocalTrade("Trade timed out.", true);
                }
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.PlayerTrade", __hotSection); }
        }

        // The host retains every terminal decision and replays it to a participant
        // who repeats a request, so an unanswered cancellation first asks once
        // more. Only a host that stays silent ends the wait, and then the owner
        // keeps its own escrow: a duplicate is acceptable, a loss is not.
        private void ResolvePendingCancellationWait(float now)
        {
            switch (PlayerTradeUnknownOutcome.EvaluateWait(
                now - localCancellationRequestedAt, localCancellationRerequested))
            {
                case PlayerTradeVerdictWaitAction.Rerequest:
                    RerequestCancellation();
                    break;
                case PlayerTradeVerdictWaitAction.Keep:
                    KeepUnknownEscrow("cancellation response timed out");
                    break;
            }
        }

        private void RerequestCancellation()
        {
            ulong sessionId = localSessionId;
            PlayerTradeCancellationGate gate = localCancellation;
            ActorOperationSessionBinding binding = localTradeSessionBinding;
            if (sessionId == 0UL || gate?.IsPending != true || binding == null)
                return;
            localCancellationRerequested = true;
            try
            {
                SendCancel(sessionId, localCancellationReason, binding);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[Trade] Could not repeat the cancellation request: " + ex.Message);
                if (localSessionId == sessionId && ReferenceEquals(localCancellation, gate) &&
                    PlayerTradeUnknownOutcome.Resolve(
                        PlayerTradeUnknownBoundary.CancellationSendFailed,
                        IsTradeHostReachable(binding)) == PlayerTradeUnknownResolution.KeepNow)
                    KeepUnknownEscrow("cancellation could not be sent");
            }
        }

        private bool IsTradeHostReachable(ActorOperationSessionBinding binding)
        {
            return binding != null && IsCurrentTradeSession(binding) &&
                (binding.Role == ActorOperationSessionRole.Host ||
                 IsCurrentLobbyMember(new CSteamID(binding.HostSteamId)));
        }

        public bool TrySelectInteractionTarget(
            InteractionComponent interaction,
            out WorldGameObject target,
            out CSteamID targetSteamId)
        {
            target = null;
            targetSteamId = CSteamID.Nil;
            if (!CanOfferTrade(interaction) || HasPickableDrop(interaction))
            {
                ClearInteractionPrompt();
                return false;
            }

            Vector3 localPosition = interaction.wgo.transform.position;
            float closestSqr = InteractionDistance * InteractionDistance;
            CSteamID closestId = CSteamID.Nil;
            List<KeyValuePair<CSteamID, PlayerComponent>> remotes =
                OnlineCoopManager.Instance.GetRemotePlayersSnapshot();

            for (int i = 0; i < remotes.Count; i++)
            {
                if (GameTimeSync.Instance?.IsPeerSleeping(remotes[i].Key) == true)
                    continue;

                WorldGameObject candidate = remotes[i].Value?.wgo;
                if (candidate == null || !candidate.gameObject.activeInHierarchy)
                    continue;

                Vector3 delta = candidate.transform.position - localPosition;
                float sqr = delta.x * delta.x + delta.y * delta.y;
                if (sqr > closestSqr)
                    continue;

                closestSqr = sqr;
                closestId = remotes[i].Key;
                target = candidate;
            }

            if (target == null)
            {
                ClearInteractionPrompt();
                return false;
            }

            targetSteamId = closestId;
            return true;
        }

        public bool TryHandleInteraction(InteractionComponent interaction)
        {
            if (!TryResolveCurrentLocalCharacter(
                    "interaction",
                    out WorldGameObject localPlayer) ||
                interaction?.wgo != localPlayer ||
                promptTarget == null || interaction.nearest != promptTarget ||
                promptTargetSteamId == CSteamID.Nil)
            {
                return false;
            }

            // A roster update can arrive between displaying the prompt and the
            // interaction key press. Consume that stale player interaction so it
            // cannot fall through to WorldGameObject.Interact as the player sleeps.
            if (GameTimeSync.Instance?.IsPeerSleeping(promptTargetSteamId) == true)
            {
                string sleeper = GetName(promptTargetSteamId);
                ClearInteractionPrompt();
                ReportTradeNotice(sleeper + " is asleep and cannot trade.", "Asleep", true);
                return true;
            }

            if (HasPickableDrop(interaction))
            {
                // The key picks up the highlighted drop (the game's own order).
                ClearInteractionPrompt();
                return false;
            }

            if (!CanOfferTrade(interaction) ||
                !IsPromptTargetStillValid(interaction.wgo))
            {
                return false;
            }

            CSteamID target = promptTargetSteamId;
            CoopMod.Logger.LogInfo(
                $"[Trade] Interaction key accepted for {GetName(target)}");
            ClearInteractionPrompt();
            RequestTrade(target);
            return true;
        }

        private bool IsPromptTargetStillValid(WorldGameObject localPlayer)
        {
            if (localPlayer == null || promptTarget == null ||
                !promptTarget.gameObject.activeInHierarchy ||
                OnlineCoopManager.Instance?.GetRemotePlayer(promptTargetSteamId) != promptTarget)
            {
                return false;
            }

            Vector3 delta = promptTarget.transform.position - localPlayer.transform.position;
            float distanceSqr = delta.x * delta.x + delta.y * delta.y;
            return distanceSqr <= InteractionDistance * InteractionDistance;
        }

        /// <summary>
        /// A drop the interaction key would pick up (a corpse, a log) is
        /// highlighted. The game picks that up before any other interaction,
        /// so trading steps aside: no prompt, and the key is not taken.
        /// </summary>
        private static bool HasPickableDrop(InteractionComponent interaction)
        {
            try
            {
                DropResGameObject drop = DropResGameObject.currently_higlighted_obj;
                BaseCharacterComponent character = interaction?.wgo?.components?.character;
                return drop != null && character != null &&
                       drop.CanPickupWithInteraction(character);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool CanOfferTrade(InteractionComponent interaction)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            BaseCharacterComponent character = interaction?.wgo?.components?.character;
            return online != null && online.IsOnlineCoopEnabled &&
                   TryResolveCurrentLocalCharacter(
                       "trade availability",
                       out WorldGameObject localPlayer) &&
                   interaction.wgo == localPlayer &&
                   character != null && character.control_enabled &&
                   (character.average_step <= 0.01f ||
                    LazyInput.GetDirection().sqrMagnitude <= 0f) &&
                   BaseGUI.all_guis_closed && !IsLocalBusy &&
                   MainGame.me?.build_mode_logics?.IsBuilding() != true;
        }

        public void ShowInteractionPrompt(WorldGameObject target, CSteamID steamId)
        {
            if (promptTarget != null && promptTarget != target)
                promptTarget.SetBubbleWidgetData((string)null, BubbleWidgetData.WidgetID.Interaction);

            bool gamepad = LazyInput.gamepad_active;
            if (promptTarget == target && promptTargetSteamId == steamId &&
                promptWasForGamepad == gamepad)
            {
                return;
            }

            promptTarget = target;
            promptTargetSteamId = steamId;
            promptWasForGamepad = gamepad;
            if (!TryResolveCurrentLocalCharacter(
                    "interaction prompt",
                    out WorldGameObject localPlayer))
            {
                ClearInteractionPrompt();
                return;
            }
            Vector3 delta = target.transform.position - localPlayer.transform.position;
            CoopMod.Logger.LogInfo(
                $"[Trade] Interaction prompt shown for {GetName(steamId)} " +
                $"(distance={Mathf.Sqrt(delta.x * delta.x + delta.y * delta.y):F1})");
            string text = GameKeyTip.Get(
                GameKey.Interaction,
                "Trade",
                true,
                false,
                true,
                false);
            target.SetBubbleWidgetData(text, BubbleWidgetData.WidgetID.Interaction);
        }

        public bool IsInteractionPromptTarget(WorldGameObject target)
        {
            return target != null && target == promptTarget;
        }

        /// <summary>
        /// Whether the "Trade" prompt currently shows over this player. Their name tag
        /// sits in the same place and is hidden meanwhile (live 12-06).
        /// </summary>
        internal bool IsInteractionPromptShownFor(ulong steamId) =>
            steamId != 0UL && promptTarget != null && promptTargetSteamId.m_SteamID == steamId;

        public void ClearInteractionPrompt()
        {
            WorldGameObject previousTarget = promptTarget;
            if (previousTarget != null)
            {
                previousTarget.SetBubbleWidgetData(
                    (string)null,
                    BubbleWidgetData.WidgetID.Interaction);

                InteractionComponent interaction =
                    MainGame.me?.player?.components?.interaction;
                if (interaction?.nearest == previousTarget)
                    interaction.nearest = null;
            }

            promptTarget = null;
            promptTargetSteamId = CSteamID.Nil;
            promptWasForGamepad = false;
        }

        private void RequestTrade(CSteamID target)
        {
            if (IsLocalBusy || target == CSteamID.Nil ||
                OnlineCoopManager.Instance?.IsRemotePlayer(target) != true)
            {
                return;
            }
            if (!TryCaptureLocalCharacter(
                    "outgoing invitation",
                    out CharacterHandleContinuation actor,
                    out WorldGameObject localPlayer))
            {
                ReportTradeNotice("Trading is not available for your character right now.", "Can't trade", true);
                return;
            }

            if (!TryGetLocalTradeHistory(out PlayerTradeInvitationHistory history))
            {
                ReportTradeNotice("Trading is not available right now.", "Can't trade", true);
                return;
            }
            ulong sessionId = CreateSessionId(actor.SteamId);
            while (sessionId == 0 || history.Contains(sessionId))
                sessionId = unchecked(sessionId + 1);
            if (!history.TryRemember(sessionId))
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] This session's trade history is full. New trades are disabled; existing decisions are retained.");
                return;
            }
            localSessionId = sessionId;
            ActorOperationSessionBinding binding = localTradeHistoryBinding;
            localTradeSessionBinding = binding;
            localCancellation = new PlayerTradeCancellationGate(localSessionId);
            localPartner = target;
            localCharacterActor = actor;
            localCharacterRoot = localPlayer.data;
            tradeBegun = false;
            localSessionLastActivityAt = Time.realtimeSinceStartup;

            CoopMod.Logger.LogInfo(
                $"[Trade] Inviting {GetName(target)} to trade (session {localSessionId})");
            GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                $"[System] Trade invitation sent to {GetName(target)}.");

            // Opened before the request goes out: a host inviter's request is
            // decided at once, and a refusal must find the window to close.
            OpenOutgoingInviteWindow(sessionId, actor, target);
            if (localSessionId == sessionId && ReferenceEquals(localCharacterActor, actor))
                SendRequest(target, sessionId, binding);
        }

        /// <summary>
        /// The inviter waits in the same window the invited player answers in,
        /// with only a Cancel button. It closes when the trade begins or ends
        /// (CloseOutgoingInviteWindow).
        /// </summary>
        private void OpenOutgoingInviteWindow(
            ulong sessionId, CharacterHandleContinuation actor, CSteamID invitee)
        {
            DialogGUI dialog = GUIElements.me?.dialog;
            if (dialog == null)
                return;
            dialog.Open(
                $"Waiting for {GetName(invitee)} to answer your trade request.",
                "Cancel",
                delegate { CancelOutgoingInvite(sessionId, actor); },
                null,
                null,
                null,
                GameKey.Back,
                GameKey.Back);
            outgoingInviteVisible = true;
            outgoingInviteLabel = dialog.label_1?.text;
        }

        private void CancelOutgoingInvite(
            ulong expectedSessionId,
            CharacterHandleContinuation expectedActor)
        {
            if (!outgoingInviteVisible)
                return;
            // The window hid itself before calling this.
            outgoingInviteVisible = false;
            outgoingInviteLabel = null;
            if (localSessionId != expectedSessionId ||
                !ReferenceEquals(localCharacterActor, expectedActor) || tradeBegun)
                return;
            CancelLocalTrade(
                $"{GetName(SteamUser.GetSteamID())} cancelled the trade request.", true);
        }

        private void CloseOutgoingInviteWindow()
        {
            if (!outgoingInviteVisible)
                return;
            outgoingInviteVisible = false;
            string label = outgoingInviteLabel;
            outgoingInviteLabel = null;
            try
            {
                // Only this trade's window: another one may have replaced it.
                DialogGUI dialog = GUIElements.me?.dialog;
                if (dialog != null && dialog.is_shown &&
                    string.Equals(dialog.label_1?.text, label, StringComparison.Ordinal))
                    dialog.Hide(true);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[Trade] Could not close the trade request window: " + ex.Message);
            }
        }

        public void HandleNetworkMessage(CSteamID sender, ref MsgReader reader)
        {
            DispatchTradeMessage(sender, ref reader, allowHostLoopback: false);
        }

        private void DispatchTradeMessage(
            CSteamID sender, ref MsgReader reader, bool allowHostLoopback)
        {
            try
            {
                // Only a fixed header may be read before independent session,
                // sender and direction admission. Never decode a stale payload.
                if (!PlayerTradeWireCodec.EnsureWireFieldCoverage() || reader.Op != Op.PlayerTrade ||
                    reader.Length > PlayerTradeWireCodec.MaxFrameBytes ||
                    reader.Remaining < PlayerTradeWireCodec.HeaderBytes ||
                    !PlayerTradeWireCodec.TryDecode(
                        reader.ReadRawBytes(PlayerTradeWireCodec.HeaderBytes),
                        out PlayerTradeWireHeader header) ||
                    !TryGetCurrentTradeSession(out ActorOperationSessionBinding binding) ||
                    !PlayerTradeWireCodec.IsAdmitted(header,
                        binding.LobbyId, binding.HostSteamId, binding.Epoch,
                        binding.LocalActorSteamId, IsHost, sender.m_SteamID,
                        IsCurrentLobbyMember(sender), allowHostLoopback) ||
                    !PlayerTradeWireCodec.EnsureWireFieldCoverage())
                    return;
                TradePhase phase = (TradePhase)header.Phase;
                // Validate the complete bounded scalar body before native Item
                // decoding can run callbacks. Keep the existing receiver grammar.
                byte[] body = reader.ReadRawBytes(reader.Remaining);
                if (!PlayerTradeBodyCodec.TryValidate((byte)phase, header.FromHost, body, 0, body.Length))
                    return;
                byte[] bodyFrame = new byte[body.Length + 1];
                bodyFrame[0] = (byte)Op.PlayerTrade;
                Buffer.BlockCopy(body, 0, bodyFrame, 1, body.Length);
                reader = new MsgReader(bodyFrame, bodyFrame.Length);
                if (header.FromHost)
                    HandleClientInbound(phase, ref reader, binding);
                else
                    HandleHostInbound(sender, phase, ref reader, binding);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[Trade] Rejected malformed message: {ex.Message}");
            }
        }

        private void HandleHostInbound(
            CSteamID sender, TradePhase phase, ref MsgReader reader,
            ActorOperationSessionBinding binding)
        {
            switch (phase)
            {
                case TradePhase.Request:
                {
                    CSteamID invitee = new CSteamID(reader.ReadUInt64());
                    ulong sessionId = reader.ReadUInt64();
                    byte protocolVersion = ReadProtocolVersion(ref reader);
                    if (reader.Remaining != 0)
                        throw new InvalidOperationException("Trade request has unsupported trailing data.");
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    HostHandleRequest(
                        sender,
                        invitee,
                        sessionId,
                        protocolVersion);
                    break;
                }
                case TradePhase.Accept:
                {
                    ulong sessionId = reader.ReadUInt64();
                    byte protocolVersion = ReadProtocolVersion(ref reader);
                    if (reader.Remaining != 0)
                        throw new InvalidOperationException("Trade acceptance has unsupported trailing data.");
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    HostHandleAccept(
                        sender,
                        sessionId,
                        protocolVersion);
                    break;
                }
                case TradePhase.Decline:
                {
                    ulong sessionId = reader.ReadUInt64();
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    HostHandleDecline(sender, sessionId);
                    break;
                }
                case TradePhase.Offer:
                {
                    ulong sessionId = reader.ReadUInt64();
                    int revision = reader.ReadInt32();
                    string inventoryJson = ReadInventorySnapshot(ref reader);
                    List<string> offer = ReadOffer(ref reader);
                    int moneyOfferBronze = ReadMoneyOffer(ref reader);
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    HostHandleOffer(
                        sender,
                        sessionId,
                        revision,
                        inventoryJson,
                        offer,
                        moneyOfferBronze);
                    break;
                }
                case TradePhase.Ready:
                {
                    if (reader.Remaining != PlayerTradeReadinessCodec.RequestBytes ||
                        !PlayerTradeReadinessCodec.TryDecodeRequest(
                            reader.ReadRawBytes(PlayerTradeReadinessCodec.RequestBytes),
                            out ulong sessionId, out int sequence, out int ownRevision,
                            out int partnerRevision, out bool ready))
                        throw new InvalidOperationException("Trade readiness request is invalid.");
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    HostHandleReady(
                        sender, sessionId, sequence, ownRevision, partnerRevision, ready);
                    break;
                }
                case TradePhase.Cancel:
                {
                    ulong sessionId = reader.ReadUInt64();
                    string reason = reader.ReadString();
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    HostHandleCancel(sender, sessionId, reason);
                    break;
                }
                case TradePhase.CommitAck:
                {
                    ulong sessionId = reader.ReadUInt64();
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    HostHandleCommitAck(sender, sessionId);
                    break;
                }
                case TradePhase.CancelSettled:
                {
                    ulong sessionId = reader.ReadUInt64();
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    HostHandleCancelSettled(sender, sessionId, binding);
                    break;
                }
            }
        }

        private void HandleClientInbound(
            TradePhase phase, ref MsgReader reader, ActorOperationSessionBinding binding)
        {
            switch (phase)
            {
                case TradePhase.Invite:
                {
                    ulong sessionId = reader.ReadUInt64();
                    CSteamID inviter = new CSteamID(reader.ReadUInt64());
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    ReceiveInvite(sessionId, inviter, binding);
                    break;
                }
                case TradePhase.Begin:
                {
                    ulong sessionId = reader.ReadUInt64();
                    CSteamID partner = new CSteamID(reader.ReadUInt64());
                    bool enableMoneyTrading = reader.Remaining > 0 && reader.ReadBool();
                    byte hostProtocolVersion = ReadProtocolVersion(ref reader);
                    if (reader.Remaining != 0)
                        throw new InvalidOperationException("Trade begin has unsupported trailing data.");
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    ReceiveBegin(
                        sessionId,
                        partner,
                        enableMoneyTrading,
                        hostProtocolVersion, binding);
                    break;
                }
                case TradePhase.Offer:
                {
                    ulong sessionId = reader.ReadUInt64();
                    int revision = reader.ReadInt32();
                    string inventoryJson = ReadInventorySnapshot(ref reader);
                    List<string> offer = ReadOffer(ref reader);
                    int moneyOfferBronze = ReadMoneyOffer(ref reader);
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    ReceiveRemoteOffer(
                        sessionId,
                        revision,
                        inventoryJson,
                        offer,
                        moneyOfferBronze, binding);
                    break;
                }
                case TradePhase.Ready:
                {
                    if (reader.Remaining != PlayerTradeReadinessCodec.StateBytes ||
                        !PlayerTradeReadinessCodec.TryDecodeState(
                            reader.ReadRawBytes(PlayerTradeReadinessCodec.StateBytes),
                            out PlayerTradeReadyState state))
                        throw new InvalidOperationException("Trade readiness state is invalid.");
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    ReceiveReadinessState(state, binding);
                    break;
                }
                case TradePhase.Cancel:
                {
                    ulong sessionId = reader.ReadUInt64();
                    string reason = reader.ReadString();
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    ReceiveCancel(sessionId, reason, binding);
                    break;
                }
                case TradePhase.Commit:
                {
                    ulong sessionId = reader.ReadUInt64();
                    int expectedRevision = reader.ReadInt32();
                    List<string> incoming = ReadOffer(ref reader);
                    int incomingMoneyBronze = ReadMoneyOffer(ref reader);
                    RequireTradeFrameEnd(ref reader, binding, phase);
                    ReceiveCommit(
                        sessionId,
                        expectedRevision,
                        incoming,
                        incomingMoneyBronze, binding);
                    break;
                }
            }
        }

        private bool TryGetCurrentTradeSession(out ActorOperationSessionBinding binding)
        {
            binding = null;
            if (!SteamManager.Initialized)
                return false;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            CSteamID lobbyId = lobby?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobby?.IsInLobby != true || lobbyId == CSteamID.Nil)
                return false;
            CSteamID actor = SteamUser.GetSteamID();
            CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobbyId);
            return ActorOperationSession.TryGetCurrent(
                lobbyId.m_SteamID, actor.m_SteamID, owner.m_SteamID,
                out binding, out ActorOperationSessionFailure _) &&
                binding != null && binding.Epoch != 0 &&
                binding.Role == (IsHost ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client);
        }

        private static bool SameTradeSession(
            ActorOperationSessionBinding first, ActorOperationSessionBinding second)
        {
            return first != null && second != null &&
                first.LobbyId == second.LobbyId && first.HostSteamId == second.HostSteamId &&
                first.LocalActorSteamId == second.LocalActorSteamId &&
                first.Role == second.Role && first.Epoch == second.Epoch;
        }

        private bool IsCurrentTradeSession(ActorOperationSessionBinding expected)
        {
            return expected != null &&
                TryGetCurrentTradeSession(out ActorOperationSessionBinding current) &&
                SameTradeSession(expected, current);
        }

        private bool IsPassiveTradeSessionCurrent(ActorOperationSessionBinding expected)
        {
            if (!object.ReferenceEquals(instance, this) || expected == null)
                return false;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || lobby == null || !lobby.IsInLobby ||
                online.IsHost != (expected.Role == ActorOperationSessionRole.Host) ||
                lobby.CurrentLobbyID.m_SteamID != expected.LobbyId ||
                !ActorOperationSession.TryGetLocalBinding(
                    expected.LobbyId, expected.LocalActorSteamId,
                    out ActorOperationSessionBinding current) ||
                !object.ReferenceEquals(current, expected))
                return false;
            return true;
        }

        private bool IsCurrentHostTrade(HostTrade trade)
        {
            return trade != null && IsCurrentTradeSession(trade.Binding) &&
                hostTrades.TryGetValue(trade.SessionId, out HostTrade current) &&
                ReferenceEquals(current, trade);
        }

        private bool TryGetHostTradeHistory(out PlayerTradeTerminalHistory history)
        {
            history = null;
            if (!IsHost || !TryGetCurrentTradeSession(out ActorOperationSessionBinding binding))
                return false;
            if (!SameTradeSession(hostTradeHistoryBinding, binding))
            {
                // Generic Shutdown can run within the same application epoch.
                // Reclaim old history only for an independently verified new
                // binding after all old active scheduling has been retired.
                if (hostTrades.Count != 0)
                    return false;
                hostTradeHistory = new PlayerTradeTerminalHistory(binding.Epoch);
                hostTradeHistoryBinding = binding;
            }
            history = hostTradeHistory;
            return history != null;
        }

        private bool TryGetLocalTradeHistory(out PlayerTradeInvitationHistory history)
        {
            history = null;
            if (!TryGetCurrentTradeSession(out ActorOperationSessionBinding binding))
                return false;
            if (!SameTradeSession(localTradeHistoryBinding, binding))
            {
                if (IsLocalBusy || localEscrowQuarantined || localCommitReceipt?.IsApplying == true ||
                    settlementInFlight)
                    return false;
                localTradeHistory = new PlayerTradeInvitationHistory(binding.Epoch);
                localTradeHistoryBinding = binding;
                localCommitReceipts.Clear();
                keptTrades.Clear();
            }
            history = localTradeHistory;
            return history != null;
        }

        private bool TryReplayHostTerminalDecision(CSteamID sender, ulong sessionId)
        {
            if (!IsCurrentLobbyMember(sender) ||
                !TryGetHostTradeHistory(out PlayerTradeTerminalHistory history))
                return true;
            if (!history.TryGet(sessionId, out PlayerTradeTerminalRecord decision) ||
                !decision.IsTerminal)
                return false;
            DeliverHostTradeDecision(history, decision, sender);
            return true;
        }

        private static string BoundTradeReason(string reason)
        {
            reason = reason ?? string.Empty;
            return reason.Length <= PlayerTradeTerminalHistory.MaxCancellationReasonLength
                ? reason : reason.Substring(0, PlayerTradeTerminalHistory.MaxCancellationReasonLength);
        }

        private void RejectHostTradeRequest(
            PlayerTradeTerminalHistory history, ulong sessionId, CSteamID inviter, string reason)
        {
            if (history.TryCancel(sessionId, BoundTradeReason(reason), out PlayerTradeTerminalRecord decision))
                DeliverHostTradeDecision(history, decision, inviter);
        }

        private void DeliverHostTradeDecision(
            PlayerTradeTerminalHistory history, PlayerTradeTerminalRecord decision, CSteamID target)
        {
            if (decision == null || !decision.IsTerminal || !decision.Includes(target.m_SteamID) ||
                !IsCurrentLobbyMember(target) ||
                !TryGetHostTradeHistory(out PlayerTradeTerminalHistory current) ||
                !ReferenceEquals(current, history) ||
                !history.TryGet(decision.SessionId, out PlayerTradeTerminalRecord retained) ||
                !ReferenceEquals(retained, decision))
                return;
            ActorOperationSessionBinding binding = hostTradeHistoryBinding;
            try
            {
                if (decision.IsCommitted)
                {
                    if (decision.CommitSnapshot.TryGetDelivery(target.m_SteamID,
                            out int revision, out List<string> incoming, out int money))
                        DeliverCommit(target, decision.SessionId, revision, incoming, money, binding);
                }
                else
                    DeliverCancel(target, decision.SessionId, decision.CancellationReason, binding);
            }
            catch (Exception ex)
            {
                // Delivery to one participant must not prevent the other from
                // receiving the frozen decision or erase its future replay.
                CoopMod.Logger.LogWarning("[Trade] Retained terminal delivery failed: " + ex.Message);
            }
        }

        private void HostHandleRequest(
            CSteamID inviter,
            CSteamID invitee,
            ulong sessionId,
            byte inviterProtocolVersion)
        {
            if (!IsCurrentLobbyMember(inviter) || sessionId == 0 ||
                !PlayerTradePartyPolicy.MayInvite(
                    inviter.m_SteamID, invitee.m_SteamID) ||
                !TryGetHostTradeHistory(out PlayerTradeTerminalHistory history))
                return;

            // The history lookup precedes fresh admission and every rejection.
            // ACK/timeout may retire scheduling, never this ID's pinned outcome.
            if (history.TryGet(sessionId, out PlayerTradeTerminalRecord registered))
            {
                if (registered.MatchesRequest(
                        inviter.m_SteamID, invitee.m_SteamID, inviterProtocolVersion))
                    DeliverHostTradeDecision(history, registered, inviter);
                return;
            }

            if (!history.TryReserve(
                    sessionId, inviter.m_SteamID, invitee.m_SteamID,
                    inviterProtocolVersion, out PlayerTradeTerminalRecord _))
            {
                // Capacity refusal latches admission closed for this epoch. This
                // unrecorded refusal cannot later collide with an accepted ID.
                if (history.AdmissionClosed)
                    DeliverCancel(inviter, sessionId,
                        "This session's trade history is full. New trades are disabled; existing decisions are retained.",
                        hostTradeHistoryBinding);
                return;
            }

            if (!IsCurrentLobbyMember(invitee))
            {
                RejectHostTradeRequest(history, sessionId, inviter, "Trade invitation was invalid.");
                return;
            }

            if (inviterProtocolVersion != TradeProtocolVersion)
            {
                RejectHostTradeRequest(history, sessionId, inviter,
                    "Trading requires matching updated trade protocol versions.");
                return;
            }

            if (IsSleepingTradeParticipant(inviter) ||
                IsSleepingTradeParticipant(invitee))
            {
                RejectHostTradeRequest(
                    history, sessionId, inviter,
                    "Sleeping players cannot trade.");
                return;
            }

            if (FindHostTradeFor(inviter) != null || FindHostTradeFor(invitee) != null)
            {
                RejectHostTradeRequest(history, sessionId, inviter, $"{GetName(invitee)} is already trading.");
                return;
            }

            if (!ArePlayersNear(inviter, invitee, InteractionDistance * 1.5f))
            {
                RejectHostTradeRequest(history, sessionId, inviter, "That player is too far away to trade.");
                return;
            }

            var trade = new HostTrade
            {
                Binding = hostTradeHistoryBinding,
                SessionId = sessionId,
                Readiness = new PlayerTradeReadinessHost(sessionId),
                Inviter = inviter,
                Invitee = invitee,
                InviterProtocolVersion = inviterProtocolVersion,
                LastActivityAt = Time.realtimeSinceStartup
            };
            hostTrades[sessionId] = trade;
            DeliverInvite(invitee, sessionId, inviter, trade.Binding);
        }

        private void HostHandleAccept(
            CSteamID sender,
            ulong sessionId,
            byte inviteeProtocolVersion)
        {
            if (TryReplayHostTerminalDecision(sender, sessionId))
                return;
            if (!hostTrades.TryGetValue(sessionId, out HostTrade trade) ||
                !PlayerTradePartyPolicy.MayAnswer(
                    sender.m_SteamID, trade.Invitee.m_SteamID, trade.Begun))
            {
                return;
            }

            if (inviteeProtocolVersion != TradeProtocolVersion ||
                trade.InviterProtocolVersion != TradeProtocolVersion)
            {
                CancelHostTrade(trade,
                    "Trading requires matching updated trade protocol versions.");
                return;
            }

            if (IsSleepingTradeParticipant(trade.Inviter) ||
                IsSleepingTradeParticipant(trade.Invitee))
            {
                CancelHostTrade(trade, "Sleeping players cannot trade.");
                return;
            }

            if (!ArePlayersNear(trade.Inviter, trade.Invitee, ActiveTradeDistance))
            {
                CancelHostTrade(trade, "Players moved too far apart.");
                return;
            }

            trade.Begun = true;
            trade.InviteeProtocolVersion = inviteeProtocolVersion;
            trade.MoneyTradingEnabled =
                trade.InviterProtocolVersion >= MoneyTradingProtocolVersion &&
                trade.InviteeProtocolVersion >= MoneyTradingProtocolVersion;
            trade.LastActivityAt = Time.realtimeSinceStartup;

            // Opening the host's local screen immediately publishes its initial
            // offer. Open the network participant first so that offer cannot
            // overtake their Begin message and get discarded as pre-session data.
            if (!TryGetCurrentLocalActorSteamId(out CSteamID local))
            {
                CancelHostTrade(
                    trade,
                    "Trade cancelled because the host character is unavailable.");
                return;
            }
            if (trade.Inviter == local)
            {
                DeliverBegin(
                    trade.Invitee,
                    sessionId,
                    trade.Inviter,
                    trade.MoneyTradingEnabled, trade.Binding);
                DeliverBegin(
                    trade.Inviter,
                    sessionId,
                    trade.Invitee,
                    trade.MoneyTradingEnabled, trade.Binding);
            }
            else
            {
                DeliverBegin(
                    trade.Inviter,
                    sessionId,
                    trade.Invitee,
                    trade.MoneyTradingEnabled, trade.Binding);
                DeliverBegin(
                    trade.Invitee,
                    sessionId,
                    trade.Inviter,
                    trade.MoneyTradingEnabled, trade.Binding);
            }
        }

        private static bool IsSleepingTradeParticipant(CSteamID player)
        {
            return GameTimeSync.Instance?.IsPeerSleeping(player) == true;
        }

        private void HostHandleDecline(CSteamID sender, ulong sessionId)
        {
            if (TryReplayHostTerminalDecision(sender, sessionId))
                return;
            if (!hostTrades.TryGetValue(sessionId, out HostTrade trade) ||
                !PlayerTradePartyPolicy.MayAnswer(
                    sender.m_SteamID, trade.Invitee.m_SteamID, trade.Begun))
            {
                return;
            }

            CancelHostTrade(trade, $"{GetName(sender)} declined the trade invitation.");
        }

        private void HostHandleOffer(
            CSteamID sender,
            ulong sessionId,
            int revision,
            string inventoryJson,
            List<string> offer,
            int moneyOfferBronze)
        {
            if (TryReplayHostTerminalDecision(sender, sessionId))
                return;
            if (!TryGetBegunHostTrade(sender, sessionId, out HostTrade trade) ||
                revision < 0 || !ValidateInventorySnapshot(inventoryJson) ||
                !ValidateOffer(offer) || !ValidateMoneyOffer(moneyOfferBronze) ||
                (!trade.MoneyTradingEnabled && moneyOfferBronze != 0))
            {
                return;
            }

            bool inviter = sender == trade.Inviter;
            if (!IsCurrentHostTrade(trade))
                return;
            if (!trade.Readiness.TryUpdateOffer(inviter, revision))
            {
                DeliverReadiness(trade);
                return;
            }

            if (inviter)
            {
                trade.InviterRevision = revision;
                trade.InviterOffer = offer;
                trade.InviterMoneyOfferBronze = moneyOfferBronze;
                trade.InviterInventoryJson = inventoryJson;
            }
            else
            {
                trade.InviteeRevision = revision;
                trade.InviteeOffer = offer;
                trade.InviteeMoneyOfferBronze = moneyOfferBronze;
                trade.InviteeInventoryJson = inventoryJson;
            }

            trade.LastActivityAt = Time.realtimeSinceStartup;
            CSteamID other = sender == trade.Inviter ? trade.Invitee : trade.Inviter;
            // Freeze both status views before local delivery can reenter and
            // publish a newer revision. Old views are ignored by version.
            PlayerTradeReadyState inviterState = trade.Readiness.GetState(true);
            PlayerTradeReadyState inviteeState = trade.Readiness.GetState(false);
            DeliverOffer(
                other,
                sessionId,
                revision,
                inventoryJson,
                offer,
                moneyOfferBronze, trade.Binding);
            DeliverReadinessState(trade.Inviter, inviterState, trade.Binding);
            DeliverReadinessState(trade.Invitee, inviteeState, trade.Binding);
        }

        private void HostHandleReady(
            CSteamID sender,
            ulong sessionId,
            int sequence,
            int ownRevision,
            int partnerRevision,
            bool ready,
            bool replay = false)
        {
            if (TryReplayHostTerminalDecision(sender, sessionId))
                return;
            if (!TryGetBegunHostTrade(sender, sessionId, out HostTrade trade))
                return;

            // TryGetBegunHostTrade performs callback-capable session proof.
            // Recheck only passive identities and schema immediately before
            // accepting consent, so reentry cannot mutate a replaced trade.
            if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage() ||
                !object.ReferenceEquals(instance, this) || trade == null ||
                trade.SessionId != sessionId || !trade.Begun || trade.Committed ||
                (sender != trade.Inviter && sender != trade.Invitee) ||
                !hostTrades.TryGetValue(sessionId, out HostTrade currentTrade) ||
                !object.ReferenceEquals(currentTrade, trade) ||
                trade.Binding == null || trade.Binding.Role != ActorOperationSessionRole.Host ||
                trade.Binding.LocalActorSteamId != trade.Binding.HostSteamId ||
                !IsPassiveTradeSessionCurrent(trade.Binding) || trade.Readiness == null)
                return;

            // Phase A SAVECUT: a readiness request can freeze a commit, so it waits while the item hold is on.
            if (!replay && TradeFramesWaitNow)
            {
                TryHoldHostTradeFrame(new HeldTradeFrame(HeldTradeFrameKind.Ready, sender.m_SteamID, sessionId,
                    sequence, ownRevision, partnerRevision, ready, null), trade);
                return;
            }

            if (!trade.Readiness.TrySetReady(
                    sender == trade.Inviter, sequence,
                    ownRevision, partnerRevision, ready))
            {
                DeliverReadiness(trade);
                return;
            }

            trade.LastActivityAt = Time.realtimeSinceStartup;
            if (!trade.Readiness.BothReady)
            {
                DeliverReadiness(trade);
                return;
            }

            if (trade.InviterOffer.Count == 0 && trade.InviteeOffer.Count == 0 &&
                trade.InviterMoneyOfferBronze == 0 &&
                trade.InviteeMoneyOfferBronze == 0)
            {
                if (!trade.Readiness.ClearReady())
                    CancelHostTrade(trade, "The trade readiness revision was exhausted.");
                else
                    DeliverReadiness(trade);
                return;
            }

            if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage())
                return;

            // Worker-bound offer items cannot be verified at this receiver
            // (the trade carries no worker custody and the host cannot prove
            // the remote escrow). Refuse before any commit is frozen or any
            // escrow is consumed; both participants keep their items and the
            // terminal cancellation settles the trade.
            if (!PlayerTradeOfferCustodyPolicy.TryAdmitOffers(
                    trade.InviterOffer,
                    trade.InviteeOffer,
                    out string offerCustodyRefusal))
            {
                CancelHostTrade(trade, offerCustodyRefusal);
                return;
            }

            PlayerTradeReadyState acceptedInviterState = trade.Readiness.GetState(true);
            PlayerTradeReadyState acceptedInviteeState = trade.Readiness.GetState(false);
            PlayerTradeReadinessHost acceptedReadiness = trade.Readiness;
            if (!PlayerTradeCommitSnapshot.TryCreate(
                    trade.SessionId,
                    trade.Inviter.m_SteamID,
                    trade.Invitee.m_SteamID,
                    trade.InviterRevision,
                    trade.InviteeRevision,
                    trade.InviterOffer,
                    trade.InviteeOffer,
                    trade.InviterMoneyOfferBronze,
                    trade.InviteeMoneyOfferBronze,
                    out PlayerTradeCommitSnapshot committed))
            {
                CancelHostTrade(trade, "The final trade offer was invalid.");
                return;
            }

            ActorOperationSessionBinding acceptedBinding = trade.Binding;
            if (!IsHostReadinessCommitCurrent(
                    trade, acceptedReadiness, acceptedBinding, committed,
                    acceptedInviterState, acceptedInviteeState))
                return;

            bool playersNear = ArePlayersNear(trade.Inviter, trade.Invitee, ActiveTradeDistance);
            // The distance lookup is callback-capable. It cannot retag an old
            // approval to a replacement revision, readiness tuple or session.
            if (!IsHostReadinessCommitCurrent(
                    trade, acceptedReadiness, acceptedBinding, committed,
                    acceptedInviterState, acceptedInviteeState))
                return;
            if (!playersNear)
            {
                CancelHostTrade(trade, "Players moved too far apart.");
                return;
            }

            if (!TryGetHostTradeHistory(out PlayerTradeTerminalHistory history) ||
                !IsHostReadinessCommitCurrent(
                    trade, acceptedReadiness, acceptedBinding, committed,
                    acceptedInviterState, acceptedInviteeState) ||
                !PlayerTradeReadinessCodec.EnsureWireFieldCoverage() ||
                !history.TryCommit(trade.SessionId, committed, out PlayerTradeTerminalRecord _))
                return;
            trade.CommitSnapshot = committed;
            trade.NextCommitSendAt = Time.realtimeSinceStartup + 2f;
            trade.LastActivityAt = Time.realtimeSinceStartup;
            DeliverFrozenCommit(trade, trade.Inviter);
            DeliverFrozenCommit(trade, trade.Invitee);
        }

        private bool IsHostReadinessCommitCurrent(
            HostTrade expectedTrade,
            PlayerTradeReadinessHost expectedReadiness,
            ActorOperationSessionBinding expectedBinding,
            PlayerTradeCommitSnapshot frozenOffer,
            PlayerTradeReadyState acceptedInviter,
            PlayerTradeReadyState acceptedInvitee)
        {
            if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage() || expectedTrade == null ||
                expectedReadiness == null || expectedBinding == null || frozenOffer == null || acceptedInviter == null ||
                acceptedInvitee == null || expectedBinding.Role != ActorOperationSessionRole.Host ||
                expectedBinding.LocalActorSteamId != expectedBinding.HostSteamId ||
                !object.ReferenceEquals(expectedTrade.Binding, expectedBinding) ||
                !hostTrades.TryGetValue(expectedTrade.SessionId, out HostTrade currentTrade) ||
                !object.ReferenceEquals(currentTrade, expectedTrade) || !expectedTrade.Begun ||
                expectedTrade.Committed || !object.ReferenceEquals(expectedTrade.Readiness, expectedReadiness) ||
                !IsPassiveTradeSessionCurrent(expectedBinding) ||
                !SameTradeSession(expectedTrade.Binding, expectedBinding) ||
                !frozenOffer.MatchesSource(expectedTrade.SessionId,
                    expectedTrade.Inviter.m_SteamID, expectedTrade.Invitee.m_SteamID,
                    expectedTrade.InviterRevision, expectedTrade.InviteeRevision,
                    expectedTrade.InviterOffer, expectedTrade.InviteeOffer,
                    expectedTrade.InviterMoneyOfferBronze, expectedTrade.InviteeMoneyOfferBronze))
                return false;

            PlayerTradeReadyState currentInviter = expectedReadiness.GetState(true);
            PlayerTradeReadyState currentInvitee = expectedReadiness.GetState(false);
            return currentInviter != null && currentInvitee != null &&
                acceptedInviter.SessionId == expectedTrade.SessionId &&
                acceptedInvitee.SessionId == expectedTrade.SessionId &&
                acceptedInviter.OwnReady && acceptedInviter.PartnerReady &&
                acceptedInvitee.OwnReady && acceptedInvitee.PartnerReady &&
                acceptedInviter.OwnRevision == expectedTrade.InviterRevision &&
                acceptedInviter.PartnerRevision == expectedTrade.InviteeRevision &&
                acceptedInvitee.OwnRevision == expectedTrade.InviteeRevision &&
                acceptedInvitee.PartnerRevision == expectedTrade.InviterRevision &&
                SameReadinessState(acceptedInviter, currentInviter) &&
                SameReadinessState(acceptedInvitee, currentInvitee);
        }

        private static bool SameReadinessState(PlayerTradeReadyState expected, PlayerTradeReadyState actual)
        {
            return expected != null && actual != null &&
                expected.SessionId == actual.SessionId &&
                expected.StateVersion == actual.StateVersion &&
                expected.RequestSequence == actual.RequestSequence &&
                expected.OwnRevision == actual.OwnRevision &&
                expected.PartnerRevision == actual.PartnerRevision &&
                expected.OwnReady == actual.OwnReady &&
                expected.PartnerReady == actual.PartnerReady;
        }

        private void HostHandleCommitAck(CSteamID sender, ulong sessionId)
        {
            if (!IsCurrentLobbyMember(sender) ||
                !TryGetHostTradeHistory(out PlayerTradeTerminalHistory _))
                return;
            ClearCommitInTransit(sender.m_SteamID, sessionId);
            if (!hostTrades.TryGetValue(sessionId, out HostTrade trade) ||
                !trade.Committed)
            {
                return;
            }

            if (sender == trade.Inviter)
                trade.InviterCommitAck = true;
            else if (sender == trade.Invitee)
                trade.InviteeCommitAck = true;
            else
                return;

            if (trade.InviterCommitAck && trade.InviteeCommitAck)
            {
                hostTrades.Remove(sessionId);
                CoopMod.Logger.LogInfo(
                    $"[Trade] Commit acknowledged by both players (session {sessionId})");
            }
        }

        // Phase A WP-14: a member's report that its side of a host cancellation has settled. It closes only that member's
        // window, and only for this trade session; everything else is ignored and the fallback stays in force.
        private void HostHandleCancelSettled(CSteamID sender, ulong sessionId, ActorOperationSessionBinding binding)
        {
            if (!IsCurrentLobbyMember(sender) ||
                !TryGetHostTradeHistory(out PlayerTradeTerminalHistory _))
                return;
            ClearTerminalCancelInTransit(sender.m_SteamID, sessionId, binding);
        }

        private void HostHandleCancel(CSteamID sender, ulong sessionId, string reason, bool replay = false)
        {
            if (TryReplayHostTerminalDecision(sender, sessionId))
                return;
            if (!hostTrades.TryGetValue(sessionId, out HostTrade trade) ||
                !PlayerTradePartyPolicy.IsParty(sender.m_SteamID,
                    trade.Inviter.m_SteamID, trade.Invitee.m_SteamID))
            {
                return;
            }
            if (trade.Committed)
            {
                // A request can cross a frozen commit in flight. Replay that
                // decision instead of authorizing a competing refund.
                DeliverFrozenCommit(trade, sender);
                return;
            }
            // Phase A SAVECUT: an uncommitted cancellation refunds the escrow, so it waits while the hold is on.
            if (!replay && TradeFramesWaitNow)
            {
                TryHoldHostTradeFrame(new HeldTradeFrame(HeldTradeFrameKind.Cancel, sender.m_SteamID, sessionId,
                    0, 0, 0, false, reason), null);
                return;
            }
            CancelHostTrade(
                trade,
                string.IsNullOrEmpty(reason) ? $"{GetName(sender)} cancelled the trade." : reason);
        }

        private void TickHostTrades(float now)
        {
            if (!TryGetHostTradeHistory(out PlayerTradeTerminalHistory history))
                return;
            // Phase A SAVECUT: held readiness and cancellations are decided here once the hold is off.
            DrainHeldTradeFrames();
            expiredHostTrades.Clear();
            // A local participant can acknowledge synchronously during a retry.
            // Iterate a stable view so that final ACK may remove its dictionary
            // entry without invalidating the coordinator's enumeration.
            hostTradeTickSnapshot.Clear();
            hostTradeTickSnapshot.AddRange(hostTrades.Values);
            foreach (HostTrade trade in hostTradeTickSnapshot)
            {
                if (!TryGetHostTradeHistory(out PlayerTradeTerminalHistory currentHistory) ||
                    !ReferenceEquals(currentHistory, history))
                    break;
                if (!hostTrades.TryGetValue(trade.SessionId, out HostTrade current) ||
                    !ReferenceEquals(current, trade))
                    continue;
                if (trade.Committed)
                {
                    if (now >= trade.NextCommitSendAt)
                    {
                        trade.NextCommitSendAt = now + 2f;
                        if (!trade.InviterCommitAck)
                        {
                            DeliverFrozenCommit(trade, trade.Inviter);
                        }
                        if (!trade.InviteeCommitAck)
                        {
                            DeliverFrozenCommit(trade, trade.Invitee);
                        }
                    }

                    // Phase A SAVECUT: the commit-ack drop waits for the hold; the resend above keeps running.
                    if (now - trade.LastActivityAt > InviteTimeoutSeconds && !SaveCutItemHold.IsHolding)
                    {
                        CoopMod.Logger.LogWarning(
                            $"[Trade] Commit acknowledgement timed out for session {trade.SessionId}");
                        expiredHostTrades.Add(trade.SessionId);
                    }
                    continue;
                }

                // Phase A SAVECUT: expiry and leave-cancellation of an open trade wait for the hold; the check runs again each tick.
                if (SaveCutItemHold.IsHolding)
                    continue;
                float timeout = trade.Begun ? ActiveTimeoutSeconds : InviteTimeoutSeconds;
                if (now - trade.LastActivityAt > timeout ||
                    !IsCurrentLobbyMember(trade.Inviter) ||
                    !IsCurrentLobbyMember(trade.Invitee) ||
                    IsSleepingTradeParticipant(trade.Inviter) ||
                    IsSleepingTradeParticipant(trade.Invitee) ||
                    (trade.Begun && !ArePlayersNear(
                        trade.Inviter,
                        trade.Invitee,
                        ActiveTradeDistance)))
                {
                    expiredHostTrades.Add(trade.SessionId);
                }
            }

            for (int i = 0; i < expiredHostTrades.Count; i++)
            {
                if (!TryGetHostTradeHistory(out PlayerTradeTerminalHistory currentHistory) ||
                    !ReferenceEquals(currentHistory, history))
                    break;
                if (hostTrades.TryGetValue(expiredHostTrades[i], out HostTrade trade))
                {
                    if (trade.Committed)
                        hostTrades.Remove(trade.SessionId);
                    else
                    {
                        string reason =
                            IsSleepingTradeParticipant(trade.Inviter) ||
                            IsSleepingTradeParticipant(trade.Invitee)
                                ? "Sleeping players cannot trade."
                                : "Trade ended because a player left or moved away.";
                        CancelHostTrade(trade, reason);
                    }
                }
            }
            hostTradeTickSnapshot.Clear();
        }

        private void CancelHostTrade(HostTrade trade, string reason)
        {
            // Publish the terminal decision before retiring active scheduling or
            // invoking a native/local callback. The history outlives both ACKs,
            // retry timeout, peer departure and ordinary coordinator cleanup.
            if (trade == null || trade.Committed ||
                !hostTrades.TryGetValue(trade.SessionId, out HostTrade current) ||
                !ReferenceEquals(current, trade) ||
                !TryGetHostTradeHistory(out PlayerTradeTerminalHistory history) ||
                !history.TryCancel(trade.SessionId, BoundTradeReason(reason),
                    out PlayerTradeTerminalRecord decision))
                return;
            hostTrades.Remove(trade.SessionId);
            if (trade.Begun)
            {
                // Phase A SAVECUT: a begun trade's escrow may still be returned after this cancellation is delivered.
                NoteTerminalCancelInTransit(trade.Inviter.m_SteamID, trade.SessionId, trade.Binding);
                NoteTerminalCancelInTransit(trade.Invitee.m_SteamID, trade.SessionId, trade.Binding);
            }
            DeliverHostTradeDecision(history, decision, trade.Inviter);
            DeliverHostTradeDecision(history, decision, trade.Invitee);
        }

        private HostTrade FindHostTradeFor(CSteamID player)
        {
            foreach (HostTrade trade in hostTrades.Values)
            {
                if (trade.Inviter == player || trade.Invitee == player)
                    return trade;
            }
            return null;
        }

        private bool TryGetBegunHostTrade(
            CSteamID sender,
            ulong sessionId,
            out HostTrade trade)
        {
            return hostTrades.TryGetValue(sessionId, out trade) && trade.Begun &&
                   !trade.Committed && IsCurrentHostTrade(trade) &&
                   PlayerTradePartyPolicy.IsParty(sender.m_SteamID,
                       trade.Inviter.m_SteamID, trade.Invitee.m_SteamID);
        }

        private void ReceiveInvite(
            ulong sessionId, CSteamID inviter, ActorOperationSessionBinding binding)
        {
            if (sessionId == 0 || inviter == CSteamID.Nil || !IsCurrentTradeSession(binding))
                return;
            if (!TryGetLocalTradeHistory(out PlayerTradeInvitationHistory history))
                return;
            if (history.Contains(sessionId))
                return;
            // Remember even invitations declined as busy. A delayed duplicate
            // must not reopen this ID or decline an already-open original.
            if (!history.TryRemember(sessionId))
            {
                SendParticipantPhase(TradePhase.Decline, sessionId, binding);
                return;
            }

            if (!TryCaptureLocalCharacter(
                    "incoming invitation",
                    out CharacterHandleContinuation actor,
                    out WorldGameObject localPlayer))
            {
                SendParticipantPhase(TradePhase.Decline, sessionId, binding);
                return;
            }
            BaseCharacterComponent localCharacter =
                localPlayer.components?.character;
            if (IsLocalBusy || !MainGame.game_started ||
                !BaseGUI.all_guis_closed || localCharacter == null ||
                !localCharacter.control_enabled)
            {
                SendParticipantPhase(TradePhase.Decline, sessionId, binding);
                return;
            }

            if (!IsCurrentTradeSession(binding) ||
                !SameTradeSession(localTradeHistoryBinding, binding))
                return;
            localSessionId = sessionId;
            localTradeSessionBinding = binding;
            localCancellation = new PlayerTradeCancellationGate(sessionId);
            localPartner = inviter;
            localCharacterActor = actor;
            localCharacterRoot = localPlayer.data;
            incomingInviteVisible = true;
            localSessionLastActivityAt = Time.realtimeSinceStartup;
            string name = GetName(inviter);

            if (GUIElements.me?.dialog == null)
            {
                DeclineIncomingInvite(sessionId, actor);
                return;
            }

            GUIElements.me.dialog.Open(
                $"{name} wants to trade with you.",
                "Accept",
                delegate { AcceptIncomingInvite(sessionId, actor); },
                "Decline",
                delegate { DeclineIncomingInvite(sessionId, actor); },
                null,
                GameKey.Select,
                GameKey.Back);
        }

        private void AcceptIncomingInvite(
            ulong expectedSessionId,
            CharacterHandleContinuation expectedActor)
        {
            if (!incomingInviteVisible ||
                !TryResolveLocalTradeCharacter(
                    expectedSessionId,
                    expectedActor,
                    "accept invitation",
                    out WorldGameObject _))
            {
                return;
            }
            incomingInviteVisible = false;
            SendParticipantPhase(TradePhase.Accept, expectedSessionId, localTradeSessionBinding);
        }

        private void DeclineIncomingInvite(
            ulong expectedSessionId,
            CharacterHandleContinuation expectedActor)
        {
            if (!incomingInviteVisible)
                return;
            if (!TryResolveLocalTradeCharacter(
                    expectedSessionId,
                    expectedActor,
                    "decline invitation",
                    out WorldGameObject _))
            {
                return;
            }
            incomingInviteVisible = false;
            ActorOperationSessionBinding binding = localTradeSessionBinding;
            SendParticipantPhase(TradePhase.Decline, expectedSessionId, binding);
            if (localSessionId == expectedSessionId && ReferenceEquals(localCharacterActor, expectedActor) &&
                SameTradeSession(localTradeSessionBinding, binding))
                ResetLocalState();
        }

        private void ReceiveBegin(
            ulong sessionId,
            CSteamID partner,
            bool enableMoneyTrading,
            byte hostProtocolVersion, ActorOperationSessionBinding binding)
        {
            if (!SameTradeSession(localTradeSessionBinding, binding) ||
                !IsCurrentTradeSession(binding) || sessionId != localSessionId || partner != localPartner ||
                tradeBegun || localCancellation?.CanEdit != true)
                return;
            // The inviter's waiting window closes before the busy check below,
            // which it would otherwise fail.
            CloseOutgoingInviteWindow();

            if (hostProtocolVersion != TradeProtocolVersion)
            {
                // No escrow is open yet; safely reject old/missing/future host
                // capabilities without quarantining an empty invitation.
                CharacterHandleContinuation rejectedActor = localCharacterActor;
                try
                {
                    SendCancel(sessionId,
                        "Trading requires matching updated trade protocol versions.", binding);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[Trade] Could not reject unsupported host: " + ex.Message);
                }
                finally
                {
                    if (localSessionId == sessionId && ReferenceEquals(localCharacterActor, rejectedActor) &&
                        SameTradeSession(localTradeSessionBinding, binding))
                        ResetLocalState();
                }
                return;
            }

            if (!TryResolveLocalTradeCharacter(
                    "begin trade",
                    out WorldGameObject localPlayer))
            {
                CancelLocalTrade(
                    "Trade cancelled because the character binding changed.",
                    true);
                return;
            }
            BaseCharacterComponent localCharacter =
                localPlayer.components?.character;
            if (!BaseGUI.all_guis_closed || localCharacter == null ||
                !localCharacter.control_enabled)
            {
                CancelLocalTrade(
                    "Trade cancelled because a player became busy.",
                    true);
                return;
            }

            // The client's own campaign head is captured here, when the trade begins.
            // Every commit is compared with it (see IsCampaignHeadStillAdmitted).
            CampaignOperationBindingStatus headStatus = CaptureCampaignHead(
                localTradeSessionBinding, out CampaignOperationBinding admittedHead);
            if (headStatus == CampaignOperationBindingStatus.Refused)
            {
                CancelLocalTrade(
                    "Trade cancelled because the campaign head could not be verified.",
                    true);
                return;
            }
            localAdmittedHead =
                headStatus == CampaignOperationBindingStatus.Bound ? admittedHead : null;
            incomingInviteVisible = false;
            localCharacterRoot = localPlayer.data;
            tradeBegun = true;
            localReadiness = new PlayerTradeReadinessGate(sessionId);
            localRevision = 0;
            remoteRevision = 0;
            localMoneyOfferBronze = 0;
            remoteMoneyOfferBronze = 0;
            moneyTradingEnabled = enableMoneyTrading;
            localSessionLastActivityAt = Time.realtimeSinceStartup;
            OpenTradeGui();
        }

        private void ReceiveRemoteOffer(
            ulong sessionId,
            int revision,
            string inventoryJson,
            List<string> offer,
            int moneyOfferBronze, ActorOperationSessionBinding binding)
        {
            if (!SameTradeSession(localTradeSessionBinding, binding) || !IsCurrentTradeSession(binding) ||
                !tradeBegun || localCommitReceipt != null || sessionId != localSessionId ||
                !TryResolveLocalTradeCharacter(
                    "receive remote offer",
                    out WorldGameObject _) ||
                revision <= remoteRevision ||
                !ValidateInventorySnapshot(inventoryJson) || !ValidateOffer(offer) ||
                !ValidateMoneyOffer(moneyOfferBronze) ||
                (!moneyTradingEnabled && moneyOfferBronze != 0))
            {
                return;
            }

            if (!IsCurrentTradeSession(binding) || sessionId != localSessionId ||
                !SameTradeSession(localTradeSessionBinding, binding))
                return;
            ApplyRemoteInventorySnapshot(inventoryJson);
            if (!IsCurrentTradeSession(binding) || sessionId != localSessionId ||
                !SameTradeSession(localTradeSessionBinding, binding))
                return;
            if (!ReplaceOfferRoot(remoteOfferRoot, offer,
                    () => IsCurrentTradeSession(binding) && sessionId == localSessionId &&
                          SameTradeSession(localTradeSessionBinding, binding)))
                return;
            if (!IsCurrentTradeSession(binding) || sessionId != localSessionId ||
                !SameTradeSession(localTradeSessionBinding, binding))
                return;
            remoteRevision = revision;
            remoteMoneyOfferBronze = moneyOfferBronze;
            localReadiness?.ObserveOffers(localRevision, remoteRevision);
            localSessionLastActivityAt = Time.realtimeSinceStartup;
            RedrawTradeGui();
        }

        private void ReceiveReadinessState(PlayerTradeReadyState state, ActorOperationSessionBinding binding)
        {
            ulong expectedSession = localSessionId;
            PlayerTradeReadinessGate expectedGate = localReadiness;
            PlayerTradeCancellationGate expectedCancellation = localCancellation;
            ActorOperationSessionBinding expectedBinding = localTradeSessionBinding;
            CharacterHandleContinuation expectedActor = localCharacterActor;
            Item expectedCharacterRoot = localCharacterRoot;
            int expectedOwnRevision = localRevision;
            int expectedPartnerRevision = remoteRevision;
            if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage() ||
                !SameTradeSession(expectedBinding, binding) || !ReferenceEquals(expectedBinding, binding) ||
                !IsCurrentTradeSession(binding) || !tradeBegun || localCommitReceipt != null ||
                expectedSession == 0 || state == null || state.SessionId != expectedSession || expectedGate == null ||
                !TryResolveLocalTradeCharacter(expectedSession, expectedActor,
                    "receive trade readiness", out WorldGameObject readinessTarget) ||
                !IsLocalReadinessContextCurrent(expectedSession, expectedGate, expectedCancellation,
                    expectedBinding, expectedActor, expectedCharacterRoot, readinessTarget,
                    expectedOwnRevision, expectedPartnerRevision) ||
                !expectedGate.TryObserveState(state))
                return;
            localSessionLastActivityAt = Time.realtimeSinceStartup;
            RedrawTradeGui();
        }

        private void ReceiveCancel(ulong sessionId, string reason, ActorOperationSessionBinding binding)
        {
            if (keptTrades.TryGetValue(sessionId, out KeptTrade keptByCancellation))
            {
                // The host cancelled a trade whose escrow the owner already kept. The
                // first verdict stands: no late commit can follow, and nothing is
                // refunded a second time.
                if (IsCurrentTradeSession(binding) &&
                    SameTradeSession(keptByCancellation.Binding, binding))
                {
                    keptByCancellation.Gate.TryAcceptLateCancellation(sessionId);
                    // Phase A WP-14: a keep that has already settled has nothing pending, so the host's window may close now.
                    // A keep whose own return is still running is acknowledged when that return settles (AttemptHeldRefund).
                    if (keptByCancellation.Gate.IsKept) SendCancelSettled(sessionId, binding);
                }
                return;
            }
            if (!SameTradeSession(localTradeSessionBinding, binding) || !IsCurrentTradeSession(binding) ||
                sessionId == 0 || sessionId != localSessionId ||
                localCancellation == null ||
                !localCancellation.TryAcceptHostCancellation(sessionId))
                return;

            PlayerTradeCancellationGate cancelledGate = localCancellation;
            CharacterHandleContinuation cancelledActor = localCharacterActor;
            bool wasOpen = tradeBegun;
            bool closeInvitation = incomingInviteVisible;
            incomingInviteVisible = false;
            if (closeInvitation && GUIElements.me?.dialog?.is_shown == true)
                GUIElements.me.dialog.Hide(true);
            CloseOutgoingInviteWindow();
            if (!IsCurrentTradeSession(binding) || sessionId != localSessionId ||
                !SameTradeSession(localTradeSessionBinding, binding) ||
                !ReferenceEquals(localCancellation, cancelledGate) ||
                !ReferenceEquals(localCharacterActor, cancelledActor))
                return;
            bool settled = CloseTradeGui(commit: false);
            if (!IsCurrentTradeSession(binding) || sessionId != localSessionId ||
                !SameTradeSession(localTradeSessionBinding, binding) ||
                !ReferenceEquals(localCancellation, cancelledGate) ||
                !ReferenceEquals(localCharacterActor, cancelledActor))
                return;
            if (settled)
            {
                ResetLocalState();
                // Phase A WP-14: the refund is placed, so the host's window for this member may close.
                SendCancelSettled(sessionId, binding);
            }
            else
                BeginRefundRetry("remote cancellation");
            if (!string.IsNullOrEmpty(reason))
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage($"[System] {reason}");
                if (wasOpen && GUIElements.me?.dialog != null)
                    GUIElements.me.dialog.OpenOK(reason);
            }
        }

        private void ReceiveCommit(
            ulong sessionId,
            int expectedRevision,
            List<string> incoming,
            int incomingMoneyBronze, ActorOperationSessionBinding binding)
        {
            if (!IsCurrentTradeSession(binding))
                return;
            if (localCommitReceipts.TryGetValue(sessionId, out LocalTradeCommit previous))
            {
                // Only the exact successfully applied delivery can inherit its
                // receipt. In-flight, failed and conflicting retries never ACK.
                if (SameTradeSession(previous.Binding, binding) &&
                    previous.Receipt.IsApplied && previous.Receipt.Matches(
                        previous.Actor.SteamId, expectedRevision, incoming, incomingMoneyBronze))
                    SendCommitAck(previous);
                return;
            }

            if (keptTrades.TryGetValue(sessionId, out KeptTrade keptTrade))
            {
                // The owner kept its escrow when this trade's outcome was unknown, and the
                // host's commit arrives after all: deliver the partner's items, once.
                ApplyLateCommit(
                    keptTrade, sessionId, expectedRevision, incoming, incomingMoneyBronze, binding);
                return;
            }

            if (!tradeBegun || !SameTradeSession(localTradeSessionBinding, binding) || sessionId != localSessionId ||
                !TryResolveLocalTradeCharacter(
                    "commit trade",
                    out WorldGameObject localPlayer) ||
                expectedRevision != localRevision ||
                (!moneyTradingEnabled && incomingMoneyBronze != 0) ||
                !PlayerTradeCommitReceipt.TryCreate(
                    sessionId, localCharacterActor.SteamId, expectedRevision,
                    incoming, incomingMoneyBronze, out PlayerTradeCommitReceipt receipt))
            {
                return;
            }

            if (!IsCampaignHeadStillAdmitted(localAdmittedHead, localTradeSessionBinding))
            {
                // The host has already committed, so the partner may hold the offered items.
                // Refunding them now would be a known duplicate. No receipt is reserved and
                // nothing is granted: the escrow stays held in memory, fail-closed, and no
                // cancel, refund or late commit can settle it (the gate is quarantined).
                QuarantineEscrow(
                    "campaign head change", notice:
                    "[System] The trade could not be completed because the campaign changed during it. " +
                    "Your offered items are held in memory and are not returned. Saving is paused until this game session ends.");
                return;
            }

            if (localCancellation == null ||
                !localCancellation.TryAcceptHostCommit(sessionId))
                return;

            var committed = new LocalTradeCommit(
                receipt, localCharacterActor, binding, localAdmittedHead);
            localCommitReceipts.Add(sessionId, committed);
            localCommitReceipt = receipt;
            Item capturedRoot = localPlayer.data;
            Item capturedEscrow = localOfferRoot;
            string partnerName = TryGetName(localPartner);
            var progress = new PlayerTradeCommitProgress(incoming.Count, incomingMoneyBronze > 0);
            // Reserve the receipt before decoding or any native callback. Even
            // failure before the first write must not reopen a terminal decision.
            bool applied = receipt.TryApply(frozenIncoming => ApplyCommitAttempt(
                frozenIncoming, receipt, incomingMoneyBronze, localPlayer, capturedRoot, progress,
                () => RequireCommitCharacter(committed, localPlayer, capturedRoot, capturedEscrow),
                () => IsCampaignHeadStillAdmitted(committed.AdmittedHead, committed.Binding),
                capturedEscrow), out Exception failure);
            if (!applied)
            {
                CoopMod.Logger.LogWarning("[Trade] Commit application did not finish safely: " + failure?.Message);
                BeginDeliveryRetry(
                    committed, progress, capturedRoot, capturedEscrow, partnerName, incomingMoneyBronze);
                return;
            }

            CompleteAppliedCommit(committed, partnerName, incomingMoneyBronze);
        }

        // One resumable attempt to grant a committed delivery to its owner's own
        // character. The ledger records every item the moment its native call
        // returned, so a resumed attempt grants only what is still owed; an item
        // whose native call failed is repeated (a duplicate at worst, never a loss).
        // Money is planned first and credited once, before the first item: an item
        // that cannot be placed holds the delivery for a retry, and the money the
        // owner is owed must not wait behind it (a held delivery is lost at exit).
        // The outgoing escrow is consumed last, and only for an active trade: a late
        // delivery's escrow is already back with its owner.
        private void ApplyCommitAttempt(
            IList<string> frozenIncoming, PlayerTradeCommitReceipt receipt,
            int incomingMoneyBronze, WorldGameObject localPlayer, Item characterRoot,
            PlayerTradeCommitProgress progress, Action requireCharacter,
            Func<bool> campaignHeadAdmitted, Item escrowToConsume)
        {
            requireCharacter();
            if (receipt == null)
                throw new InvalidOperationException("The committed trade receipt is unavailable.");
            List<PlayerTradeCommittedItemCandidate> prepared = PrepareCommittedItems(
                frozenIncoming, receipt.CopyDocumentFingerprints(), receipt.Recipient);
            requireCharacter();
            float expectedMoney = characterRoot.money;
            float resultingMoney = expectedMoney;
            int resultingBronze = 0;
            bool creditDue = incomingMoneyBronze > 0 && !progress.MoneyGranted;
            if (creditDue && !PlayerTradeCommitMoney.TryPlan(
                    expectedMoney, incomingMoneyBronze,
                    out resultingMoney, out resultingBronze))
                throw new InvalidOperationException("The trade credit cannot be represented without loss.");

            // The credit is the owner's whatever happens to the items: it is written
            // once, recorded in the ledger, and never repeated by a resumed attempt.
            if (creditDue)
            {
                RequireCampaignHead(campaignHeadAdmitted);
                GiveMoneyToLocalPlayer(
                    localPlayer, incomingMoneyBronze, expectedMoney,
                    resultingMoney, resultingBronze, requireCharacter);
                if (!progress.TryRecordMoneyGranted())
                    throw new InvalidOperationException("The trade delivery ledger is inconsistent.");
            }
            requireCharacter();
            // The head is checked before every native insertion, with the character.
            GiveItemsToLocalPlayer(localPlayer, prepared, receipt.Recipient,
                () =>
                {
                    requireCharacter();
                    RequireCampaignHead(campaignHeadAdmitted);
                }, progress);
            requireCharacter();
            if (escrowToConsume != null)
            {
                RequireCampaignHead(campaignHeadAdmitted);
                escrowToConsume.inventory.Clear();
                localMoneyOfferBronze = 0;
            }
        }

        // The receipt is now Applied. Presentation or transport failures must not
        // make the native writes retryable or authorize a refund.
        private void CompleteAppliedCommit(
            LocalTradeCommit committed, string partnerName, int incomingMoneyBronze)
        {
            try
            {
                CloseTradeGui(commit: true);
                ResetLocalState();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[Trade] Applied trade UI cleanup failed: " + ex.Message);
            }
            SendCommitAck(committed);
            try
            {
                if (incomingMoneyBronze > 0)
                    DropCollectGUI.OnMoneyCollected(BronzeToMoney(incomingMoneyBronze));
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    $"[System] Trade with {partnerName} completed.");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[Trade] Applied trade notification failed: " + ex.Message);
            }
        }

        public void CancelLocalTrade(string reason, bool notifyHost)
        {
            if (localSessionId == 0 || localCancellation == null ||
                localCancellation.IsQuarantined || localCommitReceipt != null)
                return;
            ulong sessionId = localSessionId;
            PlayerTradeCancellationGate requestedGate = localCancellation;
            ActorOperationSessionBinding requestedBinding = localTradeSessionBinding;
            if (!notifyHost)
            {
                // The host that would decide this trade is gone, so no decision
                // can ever arrive: the owner keeps its own escrow.
                KeepUnknownEscrow("the trade host is unreachable");
                return;
            }

            // Freeze before SendCancel: the host may synchronously deliver either
            // terminal decision. A cancellation request is not refund authority.
            if (!localCancellation.TryRequestCancellation(sessionId))
                return;
            localCancellationRequestedAt = Time.realtimeSinceStartup;
            localCancellationRerequested = false;
            localCancellationReason = reason ?? string.Empty;
            bool closeInvitation = incomingInviteVisible;
            incomingInviteVisible = false;
            if (closeInvitation && GUIElements.me?.dialog?.is_shown == true)
                GUIElements.me.dialog.Hide(true);
            CloseOutgoingInviteWindow();
            bool sent = true;
            try
            {
                SendCancel(sessionId, reason, requestedBinding);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[Trade] Could not request cancellation: " + ex.Message);
                sent = false;
            }
            // A host callback may already have settled this participant before
            // delivery to the other participant threw.
            if (localSessionId != sessionId ||
                !ReferenceEquals(localCancellation, requestedGate))
                return;
            if (!sent &&
                PlayerTradeUnknownOutcome.Resolve(
                    PlayerTradeUnknownBoundary.CancellationSendFailed,
                    IsTradeHostReachable(requestedBinding)) == PlayerTradeUnknownResolution.KeepNow)
            {
                KeepUnknownEscrow("cancellation could not be sent");
                return;
            }
            RedrawTradeGui();
            // Before the trade begins nothing is held; the host's answer is
            // reported when it arrives (ReceiveCancel).
            if (tradeBegun)
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] Cancellation requested. Waiting for the host's trade decision; escrow remains held.");
        }

        public void NotifyPeerLeft(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return;
            TradeHoldReleasedFor(peer.m_SteamID);
            ForgetTradeFramesOf(peer.m_SteamID);

            // Resolve the host's retained decision first, while the local
            // participant can still receive it synchronously.
            if (IsHost)
            {
                HostTrade trade = FindHostTradeFor(peer);
                if (trade != null)
                {
                    if (trade.Committed)
                    {
                        if (localSessionId == trade.SessionId &&
                            TryGetLocalTradeActorSteamId(out CSteamID localActor))
                            DeliverFrozenCommit(trade, localActor);
                    }
                    else if (!SaveCutItemHold.IsHolding)
                    {
                        // Phase A SAVECUT: while the hold is on, the tick's leave check cancels it after the hold.
                        CancelHostTrade(trade, "Trade ended because a player left.");
                    }
                }
            }
            if (localPartner == peer)
            {
                // The departed partner cannot decide this trade; the host can,
                // and it retains and replays that decision (a cancellation, or
                // the commit it already froze). Ask it and wait instead of
                // abandoning the escrow where a late decision could not reach it.
                // Only when the departed player was the host itself is there
                // nobody to ask, and the owner keeps its own escrow.
                ActorOperationSessionBinding binding = localTradeSessionBinding;
                bool hostReachable = binding != null &&
                    binding.HostSteamId != peer.m_SteamID && IsTradeHostReachable(binding);
                bool askHost = PlayerTradeUnknownOutcome.Resolve(
                    PlayerTradeUnknownBoundary.PartnerLeft, hostReachable) ==
                    PlayerTradeUnknownResolution.AskHostAndWait;
                CancelLocalTrade("Trade ended because the other player left.", askHost);
            }
        }

        public bool Shutdown()
        {
            ClearInteractionPrompt();
            // Native refund callbacks may reenter session cleanup. The grant
            // has already been consumed; do not touch its in-flight inventory.
            if (localCancellation?.IsRefunding == true ||
                localCommitReceipt?.IsApplying == true || committingTrade || settlementInFlight)
                return false;
            // A held refund or delivery gets its last attempt while the owner's
            // character can still be resolved.
            FinalHeldAttempts();
            if (localSessionId != 0 && localCancellation?.IsQuarantined != true)
                CancelLocalTrade("Trade ended because the session is closing.", true);

            bool escrowSettled = localSessionId == 0;
            if (!escrowSettled && !tradeBegun && !HasLocalEscrow() &&
                localHeldRefund == null && localHeldDelivery == null &&
                localCancellation?.IsQuarantined != true)
            {
                // A never-opened invitation has no escrow or possible delivery.
                CloseTradeGui(commit: false, retainEscrow: true);
                ResetLocalState();
                escrowSettled = true;
            }
            if (!escrowSettled &&
                PlayerTradeUnknownOutcome.Resolve(
                    PlayerTradeUnknownBoundary.SessionClosing,
                    IsTradeHostReachable(localTradeSessionBinding)) == PlayerTradeUnknownResolution.KeepNow)
            {
                // Nothing can arrive once the session is closing, so an unresolved
                // escrow goes back to its owner now ("never lose items"). A host
                // that had committed leaves, at worst, a duplicate. The character
                // is still resolvable here: every caller runs before EndSession.
                escrowSettled = KeepUnknownEscrow("session shutdown without a terminal decision");
            }
            // Retire pending invitations/offers as cancellation decisions before
            // releasing their working data. Do not forget already committed
            // decisions, and do not send new callbacks during teardown here.
            if (TryGetHostTradeHistory(out PlayerTradeTerminalHistory history))
            {
                foreach (HostTrade trade in hostTrades.Values)
                    if (!trade.Committed)
                        history.TryCancel(trade.SessionId,
                            "Trade ended because the session is closing.", out PlayerTradeTerminalRecord _);
            }
            // Phase A SAVECUT: held frames name trades that the loop above has just cancelled.
            DropTradeFramesAtSessionEnd();
            hostTrades.Clear();
            // Same-epoch cleanup/re-admission must not erase terminal history,
            // seen invitations, or applied receipts. New verified bindings are
            // the only reclamation boundary; failed local escrow still blocks it.
            return escrowSettled;
        }

        private void OpenTradeGui()
        {
            try
            {
                if (GUIElements.me?.vendor == null ||
                    !TryResolveLocalTradeGuiCharacter(
                        localSessionId,
                        localCharacterActor,
                        "open trade UI",
                        out WorldGameObject localPlayer))
                {
                    throw new InvalidOperationException("Trade UI is not available.");
                }

                tradeGui = GUIElements.me.vendor;
                localInventory = CreateLocalCharacterInventory(localPlayer);

                localOfferRoot = CreateOfferRoot();
                remoteOfferRoot = CreateOfferRoot();
                remoteInventoryRoot = CreateRemoteInventoryRoot();
                remoteInventory = BuildRemoteInventory(
                    remoteInventoryRoot,
                    GetName(localPartner));
                localOfferInventory = new MultiInventory(
                    new Inventory(localOfferRoot, ">>> Your offer >>>", ""),
                    null,
                    null);
                remoteOfferInventory = new MultiInventory(
                    new Inventory(remoteOfferRoot, $"{GetName(localPartner)}'s offer", ""),
                    null,
                    null);

                ((BaseGUI)tradeGui).Open();
                tradeGui.SetOnHide(null, true);
                tradeGui.trading = null;
                PlayerField.SetValue(tradeGui, localInventory);
                VendorField.SetValue(tradeGui, remoteInventory);
                VendorRealField.SetValue(tradeGui, remoteInventory);
                PlayerOfferField.SetValue(tradeGui, localOfferInventory);
                VendorOfferField.SetValue(tradeGui, remoteOfferInventory);
                VendorObjectField.SetValue(tradeGui, null);
                EnableTimeAfterCloseField?.SetValue(
                    tradeGui,
                    EnvironmentEngine.me != null && EnvironmentEngine.me.auto_adjust_time);
                SelectedPanelField.SetValue(tradeGui, null);
                SelectedWidgetField.SetValue(tradeGui, null);
                SelectedItemGuiField.SetValue(tradeGui, null);
                SelectedItemField.SetValue(tradeGui, null);

                tradeGui.player_panel.Open(localInventory, 1, 0, false, -1, false);
                tradeGui.vendor_panel.Open(remoteInventory, 2, 0, true, -1, false);
                tradeGui.player_panel.SetGrayToNotMainWidgets(true);
                tradeGui.player_offer_widget.Open(
                    localOfferInventory.all[0],
                    BaseGUI.for_gamepad,
                    3,
                    0,
                    false,
                    -1);
                tradeGui.vendor_offer_widget.Open(
                    remoteOfferInventory.all[0],
                    BaseGUI.for_gamepad,
                    3,
                    1,
                    false,
                    -1);

                tradeGui.player_panel.panel_title.text = "Your inventory";
                tradeGui.vendor_panel.panel_title.text =
                    $"{GetName(localPartner)}'s inventory";
                ApplyTradePanelHeads();
                ConfigureMoneyInteraction();

                RedrawTradeGui();
                if (BaseGUI.for_gamepad && tradeGui.gamepad_controller != null)
                {
                    tradeGui.gamepad_controller.ReinitItems(false);
                    tradeGui.gamepad_controller.FocusOnFirstActive(-1);
                }

                SendLocalOffer();
                CoopMod.Logger.LogInfo(
                    $"[Trade] Opened trade with {GetName(localPartner)} (session {localSessionId})");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[Trade] Could not open trade UI: {ex}");
                CancelLocalTrade("Trade could not be opened.", true);
            }
        }

        private bool CloseTradeGui(
            bool commit, bool retainEscrow = false, bool keepWithoutVerdict = false,
            bool escrowAlreadySettled = false)
        {
            bool escrowSettled = commit || escrowAlreadySettled;
            // The refund permission comes from the host's cancellation, or, only
            // for an unknown outcome that can no longer be resolved, from the
            // gate's keep. Neither exists after a commit, for a retained close, or
            // when a held retry has already returned the escrow itself.
            if (!commit && !retainEscrow && !escrowAlreadySettled &&
                (keepWithoutVerdict
                    ? localCancellation?.TryKeepWithoutVerdict(localSessionId) == true
                    : localCancellation?.TryBeginRefund(localSessionId) == true))
            {
                try
                {
                    bool itemsSettled = ReturnEscrowToInventory(keepWithoutVerdict);
                    bool moneySettled = ReturnMoneyEscrow(keepWithoutVerdict);
                    escrowSettled = itemsSettled && moneySettled;
                }
                catch (Exception ex)
                {
                    // The refund grant is already consumed. Native callbacks
                    // may have partially mutated state; never automatically retry.
                    CoopMod.Logger.LogWarning("[Trade] Refund did not finish safely: " + ex.Message);
                }
            }

            if (tradeGui == null)
                return escrowSettled;

            closingTradeGui = true;
            committingTrade = commit;
            bool presentationClosed = false;
            try
            {
                RemoveMoneyInteraction();
                if (GUIElements.me?.item_count?.is_shown == true)
                    GUIElements.me.item_count.Hide(true);
                RemoveTradeReadyIndicators();
                RestoreTradeOfferMoneyLabel();
                if (tradeGui.is_shown)
                    tradeGui.Hide(true);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[Trade] Failed while closing trade UI: {ex.Message}");
            }
            finally
            {
                try
                {
                    if (tradeGui != null && tradeGui.is_shown &&
                        tradeGui.gameObject.activeInHierarchy)
                        tradeGui.gameObject.SetActive(false);
                    presentationClosed = tradeGui == null;
                    if (tradeGui != null && !tradeGui.is_shown)
                    {
                        // Native Hide calls ResetOrder even if already hidden.
                        // Detach both offers before releasing interception, so a
                        // later Hide cannot refund retained manager-owned escrow.
                        PlayerOfferField.SetValue(tradeGui, null);
                        VendorOfferField.SetValue(tradeGui, null);
                        SelectedItemField.SetValue(tradeGui, null);
                        SelectedItemGuiField.SetValue(tradeGui, null);
                        SelectedWidgetField.SetValue(tradeGui, null);
                        SelectedPanelField.SetValue(tradeGui, null);
                        presentationClosed = true;
                    }
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[Trade] Retaining frozen trade UI ownership: " + ex.Message);
                }
                closingTradeGui = false;
                committingTrade = false;
                if (presentationClosed)
                {
                    tradeGui = null;
                    remoteInventory = null;
                    remoteOfferInventory = null;
                    remoteInventoryRoot = null;
                    remoteOfferRoot = null;
                }
                if (escrowSettled)
                {
                    localInventory = null;
                    localOfferInventory = null;
                    localOfferRoot = null;
                }
            }

            return escrowSettled;
        }

        private void ResetLocalState()
        {
            CloseOutgoingInviteWindow();
            if (localCancellation?.IsQuarantined == true)
                return;
            localSessionId = 0;
            localPartner = CSteamID.Nil;
            incomingInviteVisible = false;
            tradeBegun = false;
            localEscrowQuarantined = false;
            localCancellation = null;
            localCancellationRequestedAt = 0f;
            localCancellationRerequested = false;
            localCancellationReason = string.Empty;
            localHeldRefund = null;
            localHeldDelivery = null;
            localReadiness = null;
            localCommitReceipt = null;
            localTradeSessionBinding = null;
            localAdmittedHead = null;
            localRevision = 0;
            remoteRevision = 0;
            localMoneyOfferBronze = 0;
            remoteMoneyOfferBronze = 0;
            moneyTradingEnabled = false;
            localSessionLastActivityAt = 0f;
            localCharacterActor = null;
            localCharacterRoot = null;
        }

        public bool OwnsGui(VendorGUI gui)
        {
            // Retain interception if hiding the GUI failed. Frozen/quarantined
            // state must never fall through to vanilla escrow handlers.
            return gui != null && gui == tradeGui;
        }

        public void PatchMoveItem(VendorGUI gui, int count)
        {
            // Phase A SAVECUT: an escrow move is native-first, so it waits while the item hold is on.
            if (RefuseTradeEditWhileHeld())
                return;
            if (!OwnsGui(gui) || !CanEditLocalOffer ||
                localInventory == null || localOfferInventory == null)
                return;
            if (!TryResolveLocalTradeGuiCharacter(
                    localSessionId,
                    localCharacterActor,
                    "move trade item",
                    out WorldGameObject localPlayer))
            {
                CancelLocalTrade(
                    "Trade cancelled because the character binding changed.",
                    true);
                return;
            }

            InventoryPanelGUI panel = SelectedPanelField.GetValue(gui) as InventoryPanelGUI;
            InventoryWidget widget = SelectedWidgetField.GetValue(gui) as InventoryWidget;
            BaseItemCellGUI itemGui = SelectedItemGuiField.GetValue(gui) as BaseItemCellGUI;
            Item item = SelectedItemField.GetValue(gui) as Item;
            if (item == null || item.IsEmpty() || itemGui == null || itemGui.is_inactive_state)
                return;
            bool offering = panel == gui.player_panel;
            if (!offering && widget != gui.player_offer_widget)
                return;

            // An offer is taken out of, and taken back into, the character's own
            // inventory only. The list is built here, immediately before the
            // move, from what the resolved character carries now: the list the
            // window was opened with may name a bag that has left the inventory
            // since. The native move takes stacking items by id from the last
            // inventory of its source list, so that list must never name
            // anything that is not this character's.
            MultiInventory own = CreateLocalCharacterInventory(localPlayer);
            if (own?.all == null || own.all.Count == 0 ||
                !ReferenceEquals(own.all[0].data, localPlayer.data))
            {
                CoopMod.Logger.LogWarning(
                    "[Trade] The character's own inventory is unavailable; the offer was not changed.");
                ReportTradeNotice(
                    "Your inventory is not available right now, so the offer was not changed.",
                    "Can't change offer", true);
                return;
            }

            MultiInventory from;
            MultiInventory to;
            if (offering)
            {
                if (!HoldsItemInstance(own, item))
                {
                    RefuseOfferOfUncarriedItem(localPlayer, item);
                    return;
                }
                // P1-02: an item whose own secondary list the native item JSON
                // cannot carry cannot be published in an offer, so it is refused
                // here, before it enters the escrow.
                if (NativeItemStateBoundary.HasNestedSecondary(item, false))
                {
                    CoopMod.Logger.LogWarning(
                        "[Trade] Refused an offer of '" + item.id +
                        "': it holds a secondary_inventory list that cannot be sent.");
                    ReportTradeNotice(
                        "That item cannot be traded: it holds a list the trade cannot send.",
                        "Can't offer that", true);
                    return;
                }
                from = own;
                to = localOfferInventory;
            }
            else
            {
                // The mirror of the check above. When the selected instance is
                // no longer in the offer, the native move would take another
                // item of the same id out of it and hand back a copy of the
                // selected one: for two tools or two bags of one kind that
                // doubles one item's state and contents and loses the other's.
                if (!HoldsItemInstance(localOfferInventory, item))
                {
                    CoopMod.Logger.LogDebug(
                        "[Trade] Ignored a take-back of an item that is no longer in the offer.");
                    return;
                }
                from = localOfferInventory;
                to = own;
            }

            int moveCount = count <= 0 ? item.value : Mathf.Min(count, item.value);
            if (moveCount <= 0 || !from.MoveItemTo(to, item, moveCount, false, true))
            {
                return;
            }

            Sounds.PlaySound("item_put", null, false, 0f);
            SendLocalOffer();
            RedrawTradeGui();
            RefreshTradeSelection(gui, itemGui);
            TooltipsManager.Redraw();
        }

        // The window keeps the item that was last pointed at as its selection and
        // replaces it only on a hover event. The game's own vendor window ends
        // every move by hovering the same cell again, after the redraw, so the
        // selection becomes what that cell shows now: the next item, or nothing.
        // Without it a second press without moving the pointer or the gamepad
        // focus still names the item that just left. Presentation only: it moves
        // nothing, and the instance checks in PatchMoveItem stay the barrier for a
        // selection that is stale all the same.
        private void RefreshTradeSelection(VendorGUI gui, BaseItemCellGUI itemGui)
        {
            if (gui == null || itemGui == null || gui != tradeGui || !gui.is_shown || closingTradeGui)
                return;
            try
            {
                itemGui.OnOver(BaseGUI.for_gamepad);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug("[Trade] The trade selection could not be refreshed: " + ex.Message);
            }
        }

        public bool PatchUpdateTips(VendorGUI gui)
        {
            if (!OwnsGui(gui))
                return true;

            InventoryPanelGUI panel =
                SelectedPanelField.GetValue(gui) as InventoryPanelGUI;
            InventoryWidget widget =
                SelectedWidgetField.GetValue(gui) as InventoryWidget;
            bool remoteSelection = panel == gui.vendor_panel ||
                                   widget == gui.vendor_offer_widget;
            if (!remoteSelection && CanEditLocalOffer)
                return true;

            var tips = new List<GameKeyTip>();
            if (localCancellation?.CanEdit == true)
            {
                if (localReadiness?.CanRequest == true && localRevision > 0 && remoteRevision > 0)
                    tips.Add(GameKeyTip.Option2(
                        localReady ? "not ready" : "ready", true, true, true));
                // Cancelling stays available during a readiness wait; it does
                // not locally withdraw consent or refund the frozen offer.
                tips.Add(GameKeyTip.Close(true, true, true));
            }
            gui.button_tips.Print(tips, "   ");
            return false;
        }

        public void PatchFinishOffer()
        {
            if (RefuseTradeEditWhileHeld())
                return;
            ulong requestedSession = localSessionId;
            PlayerTradeReadinessGate requestedGate = localReadiness;
            PlayerTradeCancellationGate requestedCancellation = localCancellation;
            ActorOperationSessionBinding requestedBinding = localTradeSessionBinding;
            CharacterHandleContinuation requestedActor = localCharacterActor;
            Item requestedCharacterRoot = localCharacterRoot;
            int requestedOwnRevision = localRevision;
            int requestedPartnerRevision = remoteRevision;
            bool ready = requestedGate != null && !requestedGate.IsReady;
            if (!tradeBegun || requestedSession == 0 || requestedCancellation?.CanEdit != true ||
                requestedGate?.CanRequest != true || !PlayerTradeReadinessCodec.EnsureWireFieldCoverage() ||
                !TryResolveLocalTradeGuiCharacter(
                    requestedSession, requestedActor, "change ready state", out WorldGameObject readyTarget) ||
                !IsLocalReadinessContextCurrent(requestedSession, requestedGate, requestedCancellation,
                    requestedBinding, requestedActor, requestedCharacterRoot, readyTarget,
                    requestedOwnRevision, requestedPartnerRevision))
                return;
            if (localOfferRoot.inventory.Count == 0 && remoteOfferRoot.inventory.Count == 0 &&
                localMoneyOfferBronze == 0 && remoteMoneyOfferBronze == 0)
            {
                GUIElements.me?.dialog?.OpenOK("At least one player must offer an item or money.");
                return;
            }

            if (!PlayerTradeWireCodec.EnsureWireFieldCoverage() ||
                !requestedCancellation.CanEdit || !requestedGate.CanRequest ||
                requestedGate.IsReady == ready ||
                !IsLocalReadinessContextCurrent(requestedSession, requestedGate, requestedCancellation,
                    requestedBinding, requestedActor, requestedCharacterRoot, readyTarget,
                    requestedOwnRevision, requestedPartnerRevision) ||
                !requestedGate.TryRequest(
                    ready, requestedOwnRevision, requestedPartnerRevision, out int sequence))
                return;
            localSessionLastActivityAt = Time.realtimeSinceStartup;
            // Both Ready and Not ready remain locked until the matching host
            // response. A synchronous commit may reset this session during send.
            try
            {
                if (!SendReady(requestedSession, sequence, requestedOwnRevision, requestedPartnerRevision, ready, requestedBinding) &&
                    localSessionId == requestedSession &&
                    ReferenceEquals(localReadiness, requestedGate))
                    CancelLocalTrade("The readiness request could not be sent.", true);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[Trade] Readiness request failed: " + ex.Message);
                if (localSessionId == requestedSession &&
                    ReferenceEquals(localReadiness, requestedGate))
                    CancelLocalTrade("The readiness request could not be sent.", true);
            }
            if (localSessionId == requestedSession &&
                ReferenceEquals(localReadiness, requestedGate))
                RedrawTradeGui();
        }

        public void PatchResetOrder()
        {
            if (RefuseTradeEditWhileHeld())
                return;
            if (!tradeBegun || committingTrade || !CanEditLocalOffer ||
                !TryResolveLocalTradeGuiCharacter(
                    localSessionId,
                    localCharacterActor,
                    "clear trade offer",
                    out WorldGameObject _))
                return;
            bool itemsSettled = ReturnEscrowToInventory();
            bool moneySettled = ReturnMoneyEscrow();
            if (!itemsSettled || !moneySettled)
            {
                // The offer is only partly returned and no longer matches what the host
                // holds. Cancel the trade instead of continuing it; what is left in
                // escrow comes back through the normal refund, and its bounded retry,
                // when the host's cancellation arrives.
                CancelLocalTrade("Trade cancelled because the offer could not be cleared.", true);
                return;
            }
            if (!closingTradeGui)
            {
                SendLocalOffer();
                RedrawTradeGui();
            }
        }

        public void PatchClose()
        {
            if (RefuseTradeEditWhileHeld())
                return;
            if (!tradeBegun || localCancellation?.CanEdit != true)
                return;

            if (GUIElements.me?.dialog == null)
            {
                CancelLocalTrade("Trade cancelled.", true);
                return;
            }

            ulong callbackSessionId = localSessionId;
            CharacterHandleContinuation callbackActor = localCharacterActor;
            GUIElements.me.dialog.Open(
                "Cancel this trade?",
                "Cancel trade",
                delegate
                {
                    if (TryResolveLocalTradeGuiCharacter(
                            callbackSessionId,
                            callbackActor,
                            "confirm trade cancellation",
                            out WorldGameObject _))
                    {
                        CancelLocalTrade("Trade cancelled.", true);
                    }
                },
                "Keep trading",
                delegate
                {
                    if (TryResolveLocalTradeGuiCharacter(
                            callbackSessionId,
                            callbackActor,
                            "keep trade open",
                            out WorldGameObject _))
                    {
                        RedrawTradeGui();
                    }
                },
                null,
                GameKey.Select,
                GameKey.Back);
        }

        public bool PatchOfferIsEmpty()
        {
            return localOfferRoot == null || remoteOfferRoot == null ||
                   (localOfferRoot.inventory.Count == 0 && remoteOfferRoot.inventory.Count == 0 &&
                    localMoneyOfferBronze == 0 && remoteMoneyOfferBronze == 0);
        }

        public void RedrawTradeGui()
        {
            if (tradeGui == null || !tradeGui.is_shown)
                return;

            tradeGui.player_panel.Redraw();
            tradeGui.vendor_panel.Redraw();
            tradeGui.player_offer_widget.Redraw();
            tradeGui.vendor_offer_widget.Redraw();
            DrawTradeBalances();
            ApplyTradePanelHeads();
            UpdateTradeReadyIndicators();
            if (tradeGui.result_money != null)
            {
                ConfigureTradeOfferMoneyLabel(tradeGui.result_money);
                string local = FormatTradeMoneyOffer(localMoneyOfferBronze);
                string remote = FormatTradeMoneyOffer(remoteMoneyOfferBronze);
                tradeGui.result_money.text = local + "   |   " + remote;
            }

            bool cancelling = localCancellation?.CanEdit != true;
            bool awaitingReadiness = localReadiness?.IsAwaitingResponse == true;
            bool offersKnown = localRevision > 0 && remoteRevision > 0;
            SetButtonLabel(tradeGui.btn_confirm, cancelling ? "Cancelling..." :
                (!offersKnown ? "Waiting for offers..." :
                (awaitingReadiness ? "Waiting for host..." : (localReady ? "Not ready" : "Ready"))));
            SetButtonLabel(tradeGui.btn_cancel, "Clear offer");
            SetButtonEnabled(tradeGui.btn_confirm,
                !cancelling && offersKnown && localReadiness?.CanRequest == true);
            SetButtonEnabled(
                tradeGui.btn_cancel,
                CanEditLocalOffer && ((localOfferRoot != null && localOfferRoot.inventory.Count > 0) ||
                localMoneyOfferBronze > 0));
        }

        private void SendLocalOffer()
        {
            if (!tradeBegun || localOfferRoot == null || !CanEditLocalOffer ||
                !TryResolveLocalTradeGuiCharacter(
                    localSessionId,
                    localCharacterActor,
                    "publish trade offer",
                    out WorldGameObject _))
                return;
            localRevision++;
            ulong sessionId = localSessionId;
            int revision = localRevision;
            int money = localMoneyOfferBronze;
            CharacterHandleContinuation actor = localCharacterActor;
            ActorOperationSessionBinding binding = localTradeSessionBinding;
            PlayerTradeReadinessGate readiness = localReadiness;
            localReadiness.ObserveOffers(localRevision, remoteRevision);
            localSessionLastActivityAt = Time.realtimeSinceStartup;
            List<string> offer = SerializeOffer(localOfferRoot);
            string inventoryJson = SerializeLocalInventorySnapshot();
            // Serialization can call native game code. Never relabel an old
            // payload with a trade or application session installed by a callback.
            if (!IsCurrentTradeSession(binding) || localSessionId != sessionId ||
                localRevision != revision || !ReferenceEquals(localCharacterActor, actor) ||
                !ReferenceEquals(localReadiness, readiness) ||
                !SameTradeSession(localTradeSessionBinding, binding) || !CanEditLocalOffer)
                return;
            if (string.IsNullOrEmpty(inventoryJson))
            {
                CancelLocalTrade(
                    "Trade cancelled because the inventory snapshot was too large.",
                    true);
                return;
            }
            SendOffer(sessionId, revision, inventoryJson, offer, money, binding);
        }

        private bool ReturnEscrowToInventory(bool sessionMayHaveEnded = false)
        {
            if (localOfferRoot?.inventory == null ||
                localOfferRoot.inventory.Count == 0)
                return true;
            WorldGameObject localPlayer;
            if (sessionMayHaveEnded
                ? !TryResolveKeptEscrowCharacter("return item escrow", out localPlayer)
                : !TryResolveLocalTradeCharacter("return item escrow", out localPlayer))
            {
                return false;
            }

            MultiInventory destination =
                CreateLocalCharacterInventory(localPlayer);
            if (destination == null)
                return false;
            while (localOfferRoot.inventory.Count > 0)
            {
                Item item = localOfferRoot.inventory[0];
                try
                {
                    if (!destination.AddItem(item))
                        DropAtLocalPlayer(localPlayer, item);

                    // Remove only after this exact item has reached either the
                    // character inventory or a world drop. If a game callback
                    // throws, the current and remaining items stay in escrow for
                    // quarantine/recovery instead of disappearing with a cleared
                    // temporary list.
                    localOfferRoot.inventory.RemoveAt(0);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[Trade] Could not settle an escrowed item: " +
                        ex.Message);
                    return false;
                }
            }
            return true;
        }

        private bool ReturnMoneyEscrow(bool sessionMayHaveEnded = false)
        {
            if (localMoneyOfferBronze <= 0)
                return true;
            WorldGameObject localPlayer;
            if (sessionMayHaveEnded
                ? !TryResolveKeptEscrowCharacter("return money escrow", out localPlayer)
                : !TryResolveLocalTradeCharacter("return money escrow", out localPlayer))
            {
                return false;
            }

            Item player = localPlayer.data;
            int balanceBronze = MoneyToBronze(player.money);
            player.money = BronzeToMoney(ClampMoneyBronze(
                (long)balanceBronze + localMoneyOfferBronze));
            localMoneyOfferBronze = 0;
            return true;
        }

        // The campaign head this client admitted for a trade's session, read through the
        // session's enrollment when the trade begins. It is the client's own view only: no
        // wire field carries it, so it cannot prove the host's current head. A bound head
        // that cannot be read is refused, never treated as "no campaign".
        private static CampaignOperationBindingStatus CaptureCampaignHead(
            ActorOperationSessionBinding session, out CampaignOperationBinding head)
        {
            head = null;
            return session == null
                ? CampaignOperationBindingStatus.Refused
                : ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(
                    SteamP2PManager.Instance, session, out head);
        }

        // Callback-capable (the head read may cross storage callbacks). A trade that began
        // with no typed campaign is admitted only while still none is bound.
        private static bool IsCampaignHeadStillAdmitted(
            CampaignOperationBinding admitted, ActorOperationSessionBinding session)
        {
            if (session == null)
                return false;
            if (admitted == null)
                return CaptureCampaignHead(session, out _) ==
                    CampaignOperationBindingStatus.NoTypedCampaign;
            if (admitted.AdmittedHead == null || !admitted.IsPassiveCurrent())
                return false;
            CampaignRevisionReference current = admitted.ReadCurrentHead();
            return current != null && current == admitted.AdmittedHead;
        }

        // Checked right before each native write of a commit. A change is an exception
        // before the write, so nothing is granted for the changed head.
        private static void RequireCampaignHead(Func<bool> campaignHeadAdmitted)
        {
            if (campaignHeadAdmitted == null || !campaignHeadAdmitted())
                throw new InvalidOperationException(
                    "The campaign head changed since the trade began.");
        }

        private void RequireCommitCharacter(
            LocalTradeCommit committed, WorldGameObject player,
            Item characterRoot, Item escrowRoot)
        {
            if (!IsCurrentTradeSession(committed.Binding) ||
                !SameTradeSession(localTradeSessionBinding, committed.Binding) ||
                !ReferenceEquals(localCommitReceipt, committed.Receipt) ||
                !committed.Receipt.IsApplying || localCancellation?.IsQuarantined == true ||
                !TryResolveLocalTradeCharacter(
                    committed.Receipt.SessionId, committed.Actor,
                    "apply committed trade", out WorldGameObject current) ||
                current != player || !ReferenceEquals(current.data, characterRoot) ||
                !ReferenceEquals(localCharacterRoot, characterRoot) ||
                escrowRoot == null || !ReferenceEquals(localOfferRoot, escrowRoot))
                throw new InvalidOperationException("The committed trade character or escrow changed.");
        }

        private static List<PlayerTradeCommittedItemCandidate> PrepareCommittedItems(
            IList<string> itemJson, IList<ItemDocumentFingerprint> expectedDocuments,
            ulong recipient)
        {
            if (itemJson == null || expectedDocuments == null ||
                expectedDocuments.Count != itemJson.Count || recipient == 0UL)
                throw new InvalidOperationException(
                    "The committed trade document set is inconsistent.");
            var prepared = new List<PlayerTradeCommittedItemCandidate>(itemJson.Count);
            for (int i = 0; i < itemJson.Count; i++)
            {
                if (!PlayerTradeCommittedItemCandidate.TryPrepare(itemJson[i],
                        expectedDocuments[i], recipient,
                        out PlayerTradeCommittedItemCandidate candidate,
                        out ItemCandidateBindingFailure failure))
                    throw new InvalidOperationException(
                        "A committed item does not match its received document: " +
                        ItemCandidateBinding.Describe(failure));
                Item item = candidate.Item;
                if (item == null || item.IsEmpty() || item.definition == null)
                    throw new InvalidOperationException("A committed item could not be materialized.");
                prepared.Add(candidate);
            }
            return prepared;
        }

        private void GiveItemsToLocalPlayer(
            WorldGameObject localPlayer, List<PlayerTradeCommittedItemCandidate> items,
            ulong recipient, Action requireCharacter, PlayerTradeCommitProgress progress)
        {
            MultiInventory destination =
                CreateLocalCharacterInventory(localPlayer);
            if (destination?.all == null || destination.all.Count == 0 ||
                !ReferenceEquals(destination.all[0].data, localPlayer.data))
                throw new InvalidOperationException(
                    "The local character inventory is unavailable.");
            // A resumed attempt starts after the items its ledger already granted.
            for (int i = progress.ItemsGranted; i < items.Count; i++)
            {
                PlayerTradeCommittedItemCandidate candidate = items[i];
                requireCharacter();
                if (!candidate.MatchesRecipient(recipient))
                    throw new InvalidOperationException(
                        "The committed trade candidate's destination changed.");
                if (!candidate.IsContentCurrent(out ItemCandidateBindingFailure failure))
                    throw new InvalidOperationException(
                        "A committed item changed after its document was prepared: " +
                        ItemCandidateBinding.Describe(failure));
                Item item = candidate.Item;
                bool fits = destination.CanAddItem(item, true);
                requireCharacter();
                if (!candidate.IsContentCurrent(out failure))
                    throw new InvalidOperationException(
                        "A committed item changed before its native delivery: " +
                        ItemCandidateBinding.Describe(failure));
                // What the overflow drop put on the ground (null: the item was inserted).
                string droppedId = null;
                int offeredValue = item.value;
                if (fits)
                {
                    // MultiInventory.AddItem ignores the inner return value.
                    // A false/throwing native insertion may already be partial:
                    // never follow it by dropping the full item. A bounded resume
                    // repeats it, which can duplicate that one item and never lose it.
                    if (!destination.all[0].data.AddItem(item, true))
                        throw new InvalidOperationException("A committed item insertion failed.");
                }
                else
                    droppedId = DropCommittedItem(localPlayer, item);
                // Recorded the moment the native call returned, before anything else can fail.
                if (!progress.TryRecordItemGranted(i))
                    throw new InvalidOperationException("The trade delivery ledger is inconsistent.");
                // Told once per recorded drop, after the ledger: a resumed attempt does not repeat it.
                if (droppedId != null)
                    AnnounceOverflowDrop(droppedId, offeredValue);
                requireCharacter();
            }
        }

        private static void GiveMoneyToLocalPlayer(
            WorldGameObject localPlayer, int moneyBronze,
            float expectedMoney, float resultingMoney, int resultingBronze,
            Action requireCharacter)
        {
            if (moneyBronze == 0)
                return;
            Item player = localPlayer?.data;
            if (player == null || player.money != expectedMoney)
                throw new InvalidOperationException("The character balance changed during commit application.");

            // The commit's own character check, run again at the write itself.
            // A null check is not a permission: the caller must pass one.
            if (requireCharacter == null)
                throw new InvalidOperationException("The committed credit has no character check.");
            requireCharacter();
            player.money = resultingMoney;
            if (player.money != resultingMoney || MoneyToBronze(player.money) != resultingBronze)
                throw new InvalidOperationException("The committed credit could not be verified.");
        }

        // Puts a committed item that does not fit on the ground at the receiver's feet and
        // returns the id it landed as (the item's own, or the one replacement the game makes).
        // The drop is an ordinary world drop that the host reserves to the receiver: see AnnounceOverflowDrop.
        private static string DropCommittedItem(WorldGameObject localPlayer, Item item)
        {
            if (localPlayer == null || item == null || item.IsEmpty() ||
                MainGame.me?.world_root == null)
                throw new InvalidOperationException("The committed item drop target is unavailable.");

            // The game's own drop decides what lands: the item itself, or the one
            // replacement the game makes from the receiver's own flag (the same rule
            // the world drop lane accepts). The prediction refuses what the native
            // call would destroy, script, swap for a worker, split into several
            // drops or cannot be read, and then nothing is called.
            if (!NativeDropTransformPolicy.TryPredictPlainDrop(item, out string landedId, out string refusal))
                throw new InvalidOperationException(
                    "This committed item needs an unsupported overflow transformation: " + refusal);

            // The ordinary split-stack path returns null even on success. The
            // checked single-stack path returns its one created drop, and the
            // prediction has already ruled out every path whose return value does
            // not prove that this exact offered item arrived.
            int expectedValue = item.value;
            DropResGameObject drop = DropResGameObject.Drop(
                localPlayer.transform.position, item, MainGame.me.world_root,
                Direction.None, force_stacked_drop: true);
            if (drop == null || drop.res == null || drop.res.IsEmpty() ||
                !string.Equals(drop.res.id, landedId, StringComparison.Ordinal) ||
                drop.res.value != expectedValue)
                throw new InvalidOperationException("The committed item drop could not be verified.");
            return landedId;
        }

        // The dropped item is a world drop that the host reserves to the receiver (the trade
        // partner stands within trade distance and the game's own pickup range is wider than the
        // distance the two stand apart, so it would otherwise go straight back). The reservation
        // is the host's own: it needs nothing from this machine but the ordinary drop create. The
        // receiver is told, once, what was put on the ground. A failure to say so changes nothing.
        private static void AnnounceOverflowDrop(string landedId, int value)
        {
            try
            {
                string name = null;
                try
                {
                    name = GameBalance.me?.GetDataOrNull<ItemDefinition>(landedId)?.GetItemName(true);
                }
                catch (Exception)
                {
                }
                if (string.IsNullOrEmpty(name))
                    name = landedId;
                string what = value > 1 ? value + " x " + name : name;
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] Your inventory was full, so " + what + " from the trade was dropped at your feet and is kept for you. " +
                    "Make room and pick it up.");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[Trade] The overflow drop notice failed: " + ex.Message);
            }
        }

        private static void DropAtLocalPlayer(
            WorldGameObject localPlayer,
            Item item)
        {
            if (item == null || item.IsEmpty() || localPlayer == null)
                return;
            DropResGameObject.Drop(
                localPlayer.transform.position,
                item,
                MainGame.me.world_root,
                Direction.None);
        }

        private static Item CreateOfferRoot()
        {
            var root = new Item();
            root.inventory.Clear();
            root.SetInventorySize(OfferSlots);
            return root;
        }

        // The character's own inventory and nothing else: its root, then each bag
        // it carries. This is the game's own list for one object without its
        // world zone (the chest window builds a chest's side with it). The list
        // vanilla trading uses, GetMultiInventory, also names the storage of the
        // zone the character stands in, after the character; storage is shared
        // campaign state with its own chest lane, and a trade must neither show
        // it nor take from it nor deliver into it.
        private static MultiInventory CreateLocalCharacterInventory(
            WorldGameObject localPlayer)
        {
            return localPlayer?.GetMultiInventoryOfWGOWithoutWorldZone(true);
        }

        // True only when this very item instance lies in one of the listed inventories.
        private static bool HoldsItemInstance(MultiInventory inventories, Item item)
        {
            if (inventories?.all == null || item == null)
                return false;
            foreach (Inventory inventory in inventories.all)
            {
                List<Item> held = inventory?.data?.inventory;
                if (held == null)
                    continue;
                for (int i = 0; i < held.Count; i++)
                    if (ReferenceEquals(held[i], item))
                        return true;
            }
            return false;
        }

        // The selected item is not one the character carries now, so nothing is
        // moved. Two cases reach this. The selection can be stale: the window
        // keeps the last pointed-at item, and that item may already be in the
        // offer; like a click on an empty cell this is ignored quietly. Or the
        // item lies in storage in reach (the trade window does not list storage,
        // so this needs another window or mod): the player is told why.
        private void RefuseOfferOfUncarriedItem(WorldGameObject localPlayer, Item item)
        {
            bool inStorage = false;
            try
            {
                // Read only: the game's list of the character plus zone storage,
                // unsorted, used here to explain the refusal and for nothing else.
                inStorage = HoldsItemInstance(
                    localPlayer.GetMultiInventory(
                        null,
                        "",
                        MultiInventory.PlayerMultiInventory.DontChange,
                        false,
                        false,
                        true),
                    item);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug("[Trade] Zone storage could not be inspected: " + ex.Message);
            }
            if (!inStorage)
            {
                CoopMod.Logger.LogDebug(
                    "[Trade] Ignored an offer of an item the character no longer carries.");
                return;
            }
            CoopMod.Logger.LogInfo(
                "[Trade] Refused an offer of an item that lies in storage, not in the character's inventory.");
            ReportTradeNotice(
                "Only items your character is carrying can be offered. Take the item out of storage first.",
                "Not in your inventory", true);
        }

        private void QuarantineUnsettledEscrow(string boundary)
        {
            QuarantineEscrow(boundary);
        }

        private bool HasLocalEscrow()
        {
            return (localOfferRoot?.inventory != null && localOfferRoot.inventory.Count > 0) ||
                localMoneyOfferBronze > 0;
        }

        private void QuarantineEscrow(string boundary, bool failedCommit = false, string notice = null)
        {
            if (localEscrowQuarantined)
                return;
            localCancellation?.Quarantine(localSessionId);
            localEscrowQuarantined = true;
            localQuarantineBinding = localTradeSessionBinding;
            // Hide while interception still owns the GUI. Never let vanilla's
            // close/reset handlers touch unresolved escrow after tradeBegun clears.
            CloseTradeGui(commit: false, retainEscrow: true);
            incomingInviteVisible = false;
            tradeBegun = false;
            CoopMod.Logger.LogWarning("[Trade] Retained unsettled escrow at " + boundary);
            GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                notice ?? (failedCommit
                    ? "[System] Trade delivery did not finish safely after repeated attempts. Some items or money may already have been applied. This trade is held in memory; recovery after exiting is unavailable."
                    : "[System] Trade escrow could not be returned safely after repeated attempts. It is held in memory and another trade is blocked; recovery after exiting is unavailable."));
        }

        // "Never lose items" for a trade whose terminal decision is unknown and can
        // no longer be waited for (bounded wait over, host unreachable, session
        // closing). The owner's own escrow goes back through the same checked
        // refund a host cancellation uses, from a gate state that carries no host
        // decision: Open or Pending only, never after a commit. If the host had in
        // fact committed, the other participant already holds a copy: a duplicate,
        // accepted on purpose. A host commit that arrives later is still applied, once,
        // to the owner's own character (see ApplyLateCommit), so the partner's items
        // are not lost either. The return does not need the lobby session to be
        // current (see TryResolveKeptEscrowCharacter). Returns whether the escrow is
        // settled; a refund that cannot finish is held for a bounded retry.
        private bool KeepUnknownEscrow(string boundary)
        {
            PlayerTradeCancellationGate gate = localCancellation;
            ulong sessionId = localSessionId;
            CharacterHandleContinuation actor = localCharacterActor;
            if (gate == null || sessionId == 0UL || localCommitReceipt != null ||
                !gate.CanKeepWithoutVerdict)
                return false;

            bool hadEscrow = HasLocalEscrow();
            bool closeInvitation = incomingInviteVisible;
            incomingInviteVisible = false;
            if (closeInvitation && GUIElements.me?.dialog?.is_shown == true)
                GUIElements.me.dialog.Hide(true);
            CloseOutgoingInviteWindow();
            if (localSessionId != sessionId || !ReferenceEquals(localCancellation, gate) ||
                !ReferenceEquals(localCharacterActor, actor) || !gate.CanKeepWithoutVerdict)
                return false;

            bool settled = CloseTradeGui(commit: false, keepWithoutVerdict: true);
            if (localSessionId != sessionId || !ReferenceEquals(localCancellation, gate) ||
                !ReferenceEquals(localCharacterActor, actor) || !gate.KeptWithoutVerdict)
                return false;
            // A late host commit may still arrive for this trade, whether or not the
            // return has finished: register it before anything else can fail.
            RegisterKeptTrade(gate, sessionId, actor);
            if (!settled)
            {
                BeginRefundRetry(boundary);
                return false;
            }

            gate.MarkKeepSettled(sessionId);
            ResetLocalState();
            CoopMod.Logger.LogWarning(
                "[Trade] No terminal decision (" + boundary + "); the owner kept its escrow");
            if (hadEscrow)
                ReportTradeNotice(
                    "The trade's final decision was not received. Your offered items and money were returned to you; if the trade completed for the other player, they may hold a copy as well.",
                    "Trade items returned", false);
            else
                ReportTradeNotice(
                    "The trade ended without a decision from the host.", "Trade ended", false);
            return true;
        }

        // Feedback for a trade the local player asked for and the manager refuses,
        // or ends without a decision: the game's own floating bubble over the
        // character plus one short chat line. A repeated refusal within a few
        // seconds shares one notice. The notice never decides anything and never
        // throws.
        private void ReportTradeNotice(string chatLine, string bubbleText, bool throttle)
        {
            float now = Time.realtimeSinceStartup;
            if (throttle && now - tradeNoticeAt < TradeNoticeSeconds)
                return;
            tradeNoticeAt = now;

            try
            {
                if (SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                        out SteamIdCharacterHandle _,
                        out WorldGameObject player,
                        out CharacterHandleFailure _) && player != null)
                    EffectBubblesManager.ShowImmediately(
                        player.bubble_pos,
                        bubbleText,
                        EffectBubblesManager.BubbleColor.Red,
                        true,
                        -1f,
                        false);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug("[Trade] The trade notice bubble could not be shown: " + ex.Message);
            }

            try
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + chatLine);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug("[Trade] The trade notice chat line could not be shown: " + ex.Message);
            }
        }

        // ---- Bounded retry for what a trade still owes its owner ---------------
        //
        // A step that failed after the host's decision (a refund that could not
        // finish, the grant of a committed delivery) is neither abandoned nor
        // repeated blindly. What is still owed, the remaining escrow or the ledger of
        // what a delivery already granted, is held and retried on a bounded schedule
        // while the owner is told; only a retry still failing after its last attempt
        // falls back to the quarantine. Each attempt admits the actor again.

        private void RunLocalRetry(float now)
        {
            if (settlementInFlight || closingTradeGui || committingTrade ||
                localCommitReceipt?.IsApplying == true || localCancellation?.IsRefunding == true)
                return;
            PlayerTradeRetryClock clock =
                localHeldRefund != null ? localHeldRefund.Clock : localHeldDelivery?.Clock;
            bool parked = localHeldRefund != null ? localHeldRefund.Parked : localHeldDelivery?.Parked == true;
            if (clock == null || parked)
                return;
            switch (clock.Next(now))
            {
                case PlayerTradeRetryAction.Retry:
                    if (localHeldRefund != null)
                        AttemptHeldRefund(now);
                    else
                        AttemptHeldDelivery(now);
                    break;
                case PlayerTradeRetryAction.GiveUp:
                    GiveUpLocalRetry();
                    break;
            }
        }

        // The refund consumed its one-shot permission and did not finish. What is
        // still in escrow stays owed to the owner: hold it for a bounded retry
        // instead of abandoning it. The escrow, the captured actor and the gate stay
        // as they are; the gate's state says that the rest is still owed.
        private void BeginRefundRetry(string boundary)
        {
            PlayerTradeCancellationGate gate = localCancellation;
            if (gate == null || localHeldRefund != null || localHeldDelivery != null ||
                localEscrowQuarantined || !gate.MarkRefundIncomplete(localSessionId))
            {
                QuarantineUnsettledEscrow(boundary);
                return;
            }

            localHeldRefund = new HeldRefund(
                boundary, new PlayerTradeRetryClock(Time.realtimeSinceStartup), localTradeSessionBinding);
            // Hide while interception still owns the GUI; the escrow stays held.
            CloseTradeGui(commit: false, retainEscrow: true);
            incomingInviteVisible = false;
            tradeBegun = false;
            CoopMod.Logger.LogWarning(
                "[Trade] Holding unreturned escrow for a bounded retry at " + boundary);
            ReportTradeNotice(
                "Some of your offered items could not be returned yet. They stay held, and the game keeps trying for a few minutes.",
                "Items held", false);
        }

        private void AttemptHeldRefund(float now)
        {
            HeldRefund held = localHeldRefund;
            PlayerTradeCancellationGate gate = localCancellation;
            ulong sessionId = localSessionId;
            if (held == null || gate == null || !gate.TryBeginRefundRetry(sessionId))
                return;
            held.Clock.RecordAttempt(now);
            bool itemsReturned = false;
            bool moneyReturned = false;
            settlementInFlight = true;
            try
            {
                itemsReturned = ReturnEscrowToInventory(true);
                moneyReturned = ReturnMoneyEscrow(true);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[Trade] A held refund attempt did not finish safely: " + ex.Message);
            }
            finally
            {
                settlementInFlight = false;
            }
            if (localSessionId != sessionId || !ReferenceEquals(localCancellation, gate) ||
                !ReferenceEquals(localHeldRefund, held))
                return;
            if (!itemsReturned || !moneyReturned)
            {
                // Still owed: the next attempt resumes what is left in escrow.
                if (!gate.MarkRefundIncomplete(sessionId))
                    GiveUpLocalRetry();
                return;
            }

            bool keptEscrow = gate.KeptWithoutVerdict;
            // Phase A WP-14: the held escrow is returned now, so the host's window for this member may close.
            SendCancelSettled(sessionId, held.Binding);
            localHeldRefund = null;
            if (keptEscrow)
                gate.MarkKeepSettled(sessionId);
            CloseTradeGui(commit: false, escrowAlreadySettled: true);
            // The settled escrow's references go with it, whether or not a GUI was left to close.
            localInventory = null;
            localOfferInventory = null;
            localOfferRoot = null;
            ResetLocalState();
            ReportTradeNotice(
                keptEscrow
                    ? "Your offered items and money were returned to you after all; if the trade completed for the other player, they may hold a copy as well."
                    : "Your held trade items were returned to you.",
                "Items returned", false);
        }

        // The committed delivery did not finish. The host's decision stands and the
        // receipt keeps the delivery's identity; the ledger says what was granted.
        // Hold the rest for a bounded retry instead of quarantining it. The outgoing
        // escrow stays untouched until the whole delivery has been granted.
        private void BeginDeliveryRetry(
            LocalTradeCommit committed, PlayerTradeCommitProgress progress,
            Item characterRoot, Item escrow, string partnerName, int incomingMoneyBronze)
        {
            if (localHeldRefund != null || localHeldDelivery != null || localEscrowQuarantined ||
                !committed.Receipt.CanRetryApply)
            {
                QuarantineEscrow("commit application", failedCommit: true);
                return;
            }

            localHeldDelivery = new HeldDelivery(
                committed, progress, incomingMoneyBronze, partnerName, characterRoot,
                escrow, null, new PlayerTradeRetryClock(Time.realtimeSinceStartup));
            CloseTradeGui(commit: false, retainEscrow: true);
            incomingInviteVisible = false;
            tradeBegun = false;
            CoopMod.Logger.LogWarning("[Trade] Holding a committed delivery for a bounded retry");
            ReportTradeNotice(
                "Some traded items could not be placed in your inventory yet. Make room: the game keeps trying for a few minutes.",
                "Make room", false);
        }

        private void AttemptHeldDelivery(float now)
        {
            HeldDelivery held = localHeldDelivery;
            if (held == null || !ReferenceEquals(localCommitReceipt, held.Committed.Receipt))
                return;
            held.Clock.RecordAttempt(now);
            if (!TryResolveCapturedCharacter(
                    "retry trade delivery", held.Committed.Actor, held.CharacterRoot,
                    out WorldGameObject localPlayer))
                return;
            bool applied;
            Exception failure;
            settlementInFlight = true;
            try
            {
                applied = held.Committed.Receipt.TryRetryApply(frozenIncoming => ApplyCommitAttempt(
                    frozenIncoming, held.Committed.Receipt, held.IncomingMoneyBronze,
                    localPlayer, held.CharacterRoot,
                    held.Progress, () => RequireHeldDeliveryCharacter(held, localPlayer),
                    () => IsCampaignHeadStillAdmitted(held.Committed.AdmittedHead, held.Committed.Binding),
                    held.EscrowToConsume), out failure);
            }
            finally
            {
                settlementInFlight = false;
            }
            if (!ReferenceEquals(localHeldDelivery, held))
                return;
            if (!applied)
            {
                CoopMod.Logger.LogWarning(
                    "[Trade] A held delivery attempt did not finish safely: " + failure?.Message);
                if (!held.Committed.Receipt.CanRetryApply)
                    GiveUpLocalRetry();
                return;
            }

            localHeldDelivery = null;
            CompleteAppliedCommit(held.Committed, held.PartnerName, held.IncomingMoneyBronze);
        }

        // The scheduled attempts are used up. What is still owed is not dropped or
        // quarantined: it stays held, and the one attempt left, at teardown while the
        // owner's character can still be resolved, may yet settle it. The owner is told.
        private void GiveUpLocalRetry()
        {
            HeldRefund refund = localHeldRefund;
            HeldDelivery delivery = localHeldDelivery;
            if (refund != null)
                refund.Parked = true;
            else if (delivery != null)
                delivery.Parked = true;
            else
                return;
            CoopMod.Logger.LogError(
                "[Trade] The bounded retry is used up; what is still owed stays held in memory until teardown");
            ReportTradeNotice(
                refund != null
                    ? "Your offered items still could not be returned after repeated attempts. They stay held in memory until you leave; recovery after exiting is unavailable. Saving is paused until then."
                    : "The traded items still could not be placed in your inventory after repeated attempts. They stay held in memory until you leave; recovery after exiting is unavailable. Saving is paused until then.",
                "Items held", false);
        }

        // Teardown is the last moment the owner's character can still be resolved:
        // every held refund or delivery gets one more attempt before it is lost.
        private void FinalHeldAttempts()
        {
            float now = Time.realtimeSinceStartup;
            if (localHeldRefund != null)
                AttemptHeldRefund(now);
            else if (localHeldDelivery != null)
                AttemptHeldDelivery(now);
            for (int i = lateDeliveries.Count - 1; i >= 0; i--)
            {
                if (i < lateDeliveries.Count)
                    AttemptLateDelivery(lateDeliveries[i], now);
            }
            if (lateDeliveries.Count > 0)
            {
                CoopMod.Logger.LogError(
                    "[Trade] " + lateDeliveries.Count + " late trade delivery(ies) could not be placed before the session closed");
                ReportTradeNotice(
                    "Some items from a late trade delivery could not be placed in your inventory before the session closed.",
                    "Trade items held", false);
            }
            // What is still held is dropped here, after its last attempt and report: the player has been told it is
            // lost. Kept, it would refuse saves in a later session, or be placed into a later session's character.
            int dropped = lateDeliveries.Count;
            lateDeliveries.Clear();
            if (dropped > 0)
                CoopMod.Logger.LogError("[Trade] Dropped " + dropped + " late trade delivery(ies) at shutdown");
        }

        private void RegisterKeptTrade(
            PlayerTradeCancellationGate gate, ulong sessionId, CharacterHandleContinuation actor)
        {
            if (gate == null || actor == null || localCharacterRoot == null ||
                localTradeSessionBinding == null || keptTrades.Count >= MaximumKeptTrades)
            {
                CoopMod.Logger.LogWarning(
                    "[Trade] A kept trade could not be registered; a late host commit for it would be refused");
                return;
            }

            keptTrades[sessionId] = new KeptTrade(
                gate, actor, localTradeSessionBinding, localCharacterRoot, localRevision,
                moneyTradingEnabled, TryGetName(localPartner), localAdmittedHead);
        }

        // The host's commit for a trade whose escrow the owner already kept. It is
        // authenticated like any commit (frame admission, current session) and must
        // name the same trade, session and offer revision. It applies once: the
        // gate accepts one late commit, the receipt reserves the attempt before any
        // native callback, and a duplicate only re-acknowledges. The owner keeps its
        // own items and receives the partner's: a duplicate, accepted on purpose,
        // instead of the partner's offered items being lost.
        private void ApplyLateCommit(
            KeptTrade kept, ulong sessionId, int expectedRevision, List<string> incoming,
            int incomingMoneyBronze, ActorOperationSessionBinding binding)
        {
            if (!SameTradeSession(kept.Binding, binding) || expectedRevision != kept.Revision ||
                (!kept.MoneyTradingEnabled && incomingMoneyBronze != 0) ||
                settlementInFlight || localCommitReceipt?.IsApplying == true ||
                !TryResolveCapturedCharacter(
                    "apply late trade delivery", kept.Actor, kept.CharacterRoot,
                    out WorldGameObject localPlayer) ||
                !PlayerTradeCommitReceipt.TryCreate(
                    sessionId, kept.Actor.SteamId, expectedRevision,
                    incoming, incomingMoneyBronze, out PlayerTradeCommitReceipt receipt))
                return;
            if (!kept.Gate.TryAcceptLateCommit(sessionId))
                return;

            var committed = new LocalTradeCommit(receipt, kept.Actor, binding, kept.AdmittedHead);
            localCommitReceipts.Add(sessionId, committed);
            var progress = new PlayerTradeCommitProgress(incoming.Count, incomingMoneyBronze > 0);
            var held = new HeldDelivery(
                committed, progress, incomingMoneyBronze, kept.PartnerName, kept.CharacterRoot,
                null, kept, new PlayerTradeRetryClock(Time.realtimeSinceStartup));
            bool applied;
            Exception failure;
            settlementInFlight = true;
            try
            {
                applied = receipt.TryApply(frozenIncoming => ApplyCommitAttempt(
                    frozenIncoming, receipt, incomingMoneyBronze, localPlayer, kept.CharacterRoot, progress,
                    () => RequireHeldDeliveryCharacter(held, localPlayer),
                    () => IsCampaignHeadStillAdmitted(committed.AdmittedHead, committed.Binding), null),
                    out failure);
            }
            finally
            {
                settlementInFlight = false;
            }
            if (!applied)
            {
                HoldLateDelivery(held, failure);
                return;
            }

            CompleteLateDelivery(held);
        }

        private void HoldLateDelivery(HeldDelivery held, Exception failure)
        {
            CoopMod.Logger.LogWarning(
                "[Trade] A late trade delivery did not finish safely: " + failure?.Message);
            if (lateDeliveries.Count >= MaximumLateDeliveries || !held.Committed.Receipt.CanRetryApply)
            {
                CoopMod.Logger.LogError(
                    "[Trade] A late trade delivery could not be held for a retry");
                ReportTradeNotice(
                    "Some items from a late trade delivery could not be placed in your inventory and cannot be retried.",
                    "Trade items held", false);
                return;
            }

            lateDeliveries.Add(held);
            ReportTradeNotice(
                "Some items from a late trade delivery could not be placed in your inventory yet. Make room: the game keeps trying for a few minutes. Saving waits until they are placed or you leave.",
                "Make room", false);
        }

        private void RunLateDeliveryRetries(float now)
        {
            if (lateDeliveries.Count == 0 || settlementInFlight || closingTradeGui ||
                committingTrade || localCommitReceipt?.IsApplying == true)
                return;
            for (int i = lateDeliveries.Count - 1; i >= 0; i--)
            {
                if (i >= lateDeliveries.Count)
                    continue;
                HeldDelivery held = lateDeliveries[i];
                if (held.Parked)
                    continue;
                switch (held.Clock.Next(now))
                {
                    case PlayerTradeRetryAction.Retry:
                        AttemptLateDelivery(held, now);
                        break;
                    case PlayerTradeRetryAction.GiveUp:
                        held.Parked = true;
                        CoopMod.Logger.LogError("[Trade] Gave up placing a late trade delivery");
                        ReportTradeNotice(
                            "Some items from a late trade delivery still could not be placed in your inventory. They stay held in memory only. Saving waits until they are placed or you leave.",
                            "Trade items held", false);
                        break;
                }
            }
        }

        private void AttemptLateDelivery(HeldDelivery held, float now)
        {
            KeptTrade kept = held.Kept;
            if (kept == null || settlementInFlight)
                return;
            held.Clock.RecordAttempt(now);
            if (!TryResolveCapturedCharacter(
                    "retry late trade delivery", kept.Actor, kept.CharacterRoot,
                    out WorldGameObject localPlayer))
                return;
            bool applied;
            Exception failure;
            settlementInFlight = true;
            try
            {
                applied = held.Committed.Receipt.TryRetryApply(frozenIncoming => ApplyCommitAttempt(
                    frozenIncoming, held.Committed.Receipt, held.IncomingMoneyBronze,
                    localPlayer, kept.CharacterRoot,
                    held.Progress, () => RequireHeldDeliveryCharacter(held, localPlayer),
                    () => IsCampaignHeadStillAdmitted(held.Committed.AdmittedHead, held.Committed.Binding),
                    null), out failure);
            }
            finally
            {
                settlementInFlight = false;
            }
            if (!applied)
            {
                CoopMod.Logger.LogWarning(
                    "[Trade] A held late delivery attempt did not finish safely: " + failure?.Message);
                return;
            }

            lateDeliveries.Remove(held);
            CompleteLateDelivery(held);
        }

        private void CompleteLateDelivery(HeldDelivery held)
        {
            SendCommitAck(held.Committed);
            try
            {
                if (held.IncomingMoneyBronze > 0)
                    DropCollectGUI.OnMoneyCollected(BronzeToMoney(held.IncomingMoneyBronze));
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    $"[System] Trade with {held.PartnerName} completed late: you received its items and kept your own.");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[Trade] Late trade notification failed: " + ex.Message);
            }
        }

        // The delivery's owner is the character it was captured for, nobody else:
        // the same live trade (or kept trade), the receipt mid-attempt, and the very
        // character root the escrow came from. A held retry may run after the lobby
        // session ended, so it relies on the captured identity, not on the session.
        private void RequireHeldDeliveryCharacter(HeldDelivery held, WorldGameObject player)
        {
            LocalTradeCommit committed = held.Committed;
            bool sameDelivery = held.Kept == null
                ? ReferenceEquals(localHeldDelivery, held) &&
                    ReferenceEquals(localCommitReceipt, committed.Receipt) &&
                    localCancellation?.IsQuarantined != true &&
                    ReferenceEquals(localCharacterRoot, held.CharacterRoot) &&
                    held.EscrowToConsume != null &&
                    ReferenceEquals(localOfferRoot, held.EscrowToConsume)
                : localCommitReceipts.TryGetValue(
                    committed.Receipt.SessionId, out LocalTradeCommit registered) &&
                    ReferenceEquals(registered, committed);
            if (!sameDelivery || !committed.Receipt.IsApplying ||
                !TryResolveCapturedCharacter(
                    "apply held trade delivery", committed.Actor, held.CharacterRoot,
                    out WorldGameObject current) ||
                current != player)
                throw new InvalidOperationException(
                    "The held trade delivery's character or escrow changed.");
        }

        private bool TryResolveCapturedCharacter(
            string operation, CharacterHandleContinuation actor, Item characterRoot,
            out WorldGameObject localPlayer)
        {
            localPlayer = null;
            if (actor == null || characterRoot == null)
            {
                ReportCharacterBindingFailure(operation, CharacterHandleFailure.AdmissionChanged);
                return false;
            }
            if (!SteamIdCharacterResolver.TryResume(
                    actor, out SteamIdCharacterHandle handle, out CharacterHandleFailure failure) ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle, out localPlayer, out failure))
            {
                localPlayer = null;
                ReportCharacterBindingFailure(operation, failure);
                return false;
            }
            if (!object.ReferenceEquals(characterRoot, localPlayer.data))
            {
                localPlayer = null;
                ReportCharacterBindingFailure(
                    operation, CharacterHandleFailure.LiveCharacterUnavailable);
                return false;
            }

            return true;
        }

        private static Item CreateRemoteInventoryRoot()
        {
            var root = new Item("player", 1);
            root.inventory.Clear();
            root.SetInventorySize(20);
            return root;
        }

        private static MultiInventory BuildRemoteInventory(Item root, string playerName)
        {
            var inventories = new List<Inventory>
            {
                new Inventory(root, $"{playerName}'s inventory", "")
            };

            if (root?.inventory != null)
            {
                for (int i = 0; i < root.inventory.Count; i++)
                {
                    Item item = root.inventory[i];
                    if (item != null && !item.IsEmpty() && item.is_bag)
                        inventories.Add(new Inventory(item, item.id, ""));
                }
            }

            return new MultiInventory(inventories);
        }

        private string SerializeLocalInventorySnapshot()
        {
            if (!TryResolveLocalTradeCharacter(
                    "serialize local inventory",
                    out WorldGameObject localPlayer))
            {
                return string.Empty;
            }
            Item root = localPlayer.data;

            // The trade peer only needs the visible inventory tree and balance.
            // Do not send stats, story params, or secondary inventory as part of
            // this UI snapshot.
            Item snapshot = CreateRemoteInventoryRoot();
            snapshot.SetInventorySize(root.inventory_size);
            snapshot.money = root.money;
            snapshot.inventory = root.inventory != null
                ? new List<Item>(root.inventory)
                : new List<Item>();
            // P1-02: this display-only view leaves out an item that holds a
            // secondary list the native item JSON cannot carry (it cannot be
            // offered either), so one such item does not stop the whole trade.
            snapshot.inventory.RemoveAll(
                held => held != null && NativeItemStateBoundary.HasNestedSecondary(held, false));
            if (!NativeItemStateBoundary.TrySerialize(snapshot,
                    ItemOwnershipContext.SteamIdCharacterState, out string json, out string error))
                throw new InvalidDataException(error);
            return !string.IsNullOrEmpty(json) && json.Length <= MaxInventoryJsonLength
                ? json
                : string.Empty;
        }

        private void ApplyRemoteInventorySnapshot(string inventoryJson)
        {
            Item snapshot = DeserializeItem(inventoryJson);
            if (snapshot == null)
                return;

            remoteInventoryRoot = snapshot;
            remoteInventory = BuildRemoteInventory(snapshot, GetName(localPartner));
            if (tradeGui == null)
                return;

            VendorField.SetValue(tradeGui, remoteInventory);
            VendorRealField.SetValue(tradeGui, remoteInventory);
            tradeGui.vendor_panel.Hide();
            tradeGui.vendor_panel.Open(remoteInventory, 2, 0, true, -1, false);
            tradeGui.vendor_panel.panel_title.text =
                $"{GetName(localPartner)}'s inventory";
            ApplyTradePanelHeads();

            if (BaseGUI.for_gamepad && tradeGui.gamepad_controller != null)
                tradeGui.gamepad_controller.ReinitItems(true);
        }

        private void DrawTradeBalances()
        {
            if (tradeGui?.player_panel?.money_label != null)
            {
                float localMoney =
                    TryResolveLocalTradeCharacter(
                        "draw local balance",
                        out WorldGameObject localPlayer)
                        ? localPlayer.data.money
                        : 0f;
                Trading.DrawMoneyOnLabel(
                    tradeGui.player_panel.money_label,
                    SanitizeMoney(localMoney),
                    true);
            }

            if (tradeGui?.vendor_panel?.money_label != null)
            {
                float remoteMoney = remoteInventoryRoot?.money ?? 0f;
                Trading.DrawMoneyOnLabel(
                    tradeGui.vendor_panel.money_label,
                    SanitizeMoney(remoteMoney),
                    true);
            }
        }

        private void ConfigureMoneyInteraction()
        {
            RemoveMoneyInteraction();
            if (!moneyTradingEnabled || tradeGui?.player_panel?.money_label == null)
                return;

            moneyTradeLabel = tradeGui.player_panel.money_label;
            moneyLabelNormalColor = moneyTradeLabel.color;

            // NGUI calculates raycast depth from widgets on the collider object (or its
            // children), not from parent widgets. Put the collider on the UILabel itself so
            // the money target participates at the same depth as the visible balance.
            moneyTradeHitbox = moneyTradeLabel.gameObject;

            int width = Mathf.Max(80, moneyTradeLabel.width + 12);
            int height = Mathf.Max(24, moneyTradeLabel.height + 8);
            Vector2 pivot = NGUIMath.GetPivotOffset(moneyTradeLabel.pivot);

            moneyTradeCollider = moneyTradeHitbox.GetComponent<BoxCollider2D>();
            ownsMoneyTradeCollider = moneyTradeCollider == null;
            if (ownsMoneyTradeCollider)
            {
                moneyTradeCollider = moneyTradeHitbox.AddComponent<BoxCollider2D>();
            }
            else
            {
                moneyTradeColliderWasEnabled = moneyTradeCollider.enabled;
                moneyTradeColliderWasTrigger = moneyTradeCollider.isTrigger;
                moneyTradeColliderOriginalSize = moneyTradeCollider.size;
                moneyTradeColliderOriginalOffset = moneyTradeCollider.offset;
            }
            moneyTradeCollider.enabled = true;
            moneyTradeCollider.isTrigger = true;
            moneyTradeCollider.size = new Vector2(width, height);
            moneyTradeCollider.offset = new Vector2(
                (0.5f - pivot.x) * moneyTradeLabel.width,
                (0.5f - pivot.y) * moneyTradeLabel.height);

            moneyTradeListener = moneyTradeHitbox.GetComponent<UIEventListener>();
            ownsMoneyTradeListener = moneyTradeListener == null;
            if (ownsMoneyTradeListener)
                moneyTradeListener = UIEventListener.Get(moneyTradeHitbox);
            ulong callbackSessionId = localSessionId;
            CharacterHandleContinuation callbackActor = localCharacterActor;
            moneyTradeHoverHandler = delegate(GameObject _, bool isOver)
            {
                if (TryResolveLocalTradeGuiCharacter(
                        callbackSessionId,
                        callbackActor,
                        "hover money offer",
                        out WorldGameObject _))
                {
                    SetMoneyHovered(isOver);
                }
            };
            moneyTradeClickHandler = delegate(GameObject _)
            {
                if (TryResolveLocalTradeGuiCharacter(
                        callbackSessionId,
                        callbackActor,
                        "select money offer",
                        out WorldGameObject _))
                {
                    OpenMoneyOfferDialog(callbackSessionId, callbackActor);
                }
            };
            moneyTradeListener.onHover += moneyTradeHoverHandler;
            moneyTradeListener.onClick += moneyTradeClickHandler;

            moneyTradeNavigation = moneyTradeHitbox.GetComponent<GamepadNavigationItem>();
            ownsMoneyTradeNavigation = moneyTradeNavigation == null;
            if (ownsMoneyTradeNavigation)
            {
                bool hadAutoScroll = moneyTradeHitbox.GetComponent<PanelAutoScroll>() != null;
                moneyTradeNavigation = moneyTradeHitbox.AddComponent<GamepadNavigationItem>();
                moneyTradeAutoScroll = moneyTradeHitbox.GetComponent<PanelAutoScroll>();
                ownsMoneyTradeAutoScroll = !hadAutoScroll && moneyTradeAutoScroll != null;
            }
            else
            {
                moneyTradeOriginalFocusCallback = NavigationFocusField?.GetValue(moneyTradeNavigation);
                moneyTradeOriginalUnfocusCallback = NavigationUnfocusField?.GetValue(moneyTradeNavigation);
                moneyTradeOriginalPressedCallback = NavigationPressedField?.GetValue(moneyTradeNavigation);
            }
            moneyTradeNavigation.SetCallbacks(
                delegate
                {
                    if (TryResolveLocalTradeGuiCharacter(
                            callbackSessionId,
                            callbackActor,
                            "focus money offer",
                            out WorldGameObject _))
                    {
                        SetMoneyHovered(true);
                    }
                },
                delegate
                {
                    if (TryResolveLocalTradeGuiCharacter(
                            callbackSessionId,
                            callbackActor,
                            "unfocus money offer",
                            out WorldGameObject _))
                    {
                        SetMoneyHovered(false);
                    }
                },
                delegate
                {
                    if (TryResolveLocalTradeGuiCharacter(
                            callbackSessionId,
                            callbackActor,
                            "activate money offer",
                            out WorldGameObject _))
                    {
                        OpenMoneyOfferDialog(callbackSessionId, callbackActor);
                    }
                });

            CoopMod.Logger.LogInfo(
                $"[Trade] Money interaction enabled (widgetDepth={moneyTradeLabel.raycastDepth}, " +
                $"size={width}x{height}, reusedCollider={!ownsMoneyTradeCollider})");
        }

        private void SetMoneyHovered(bool hovered)
        {
            if (moneyTradeLabel == null)
                return;
            moneyTradeLabel.color = hovered
                ? new Color(1f, 0.82f, 0.3f, moneyLabelNormalColor.a)
                : moneyLabelNormalColor;
            moneyTradeLabel.MarkAsChanged();
            if (hovered)
                Sounds.OnGUIHover(Sounds.ElementType.ItemCell);
        }

        private void RemoveMoneyInteraction()
        {
            if (moneyTradeLabel != null)
            {
                moneyTradeLabel.color = moneyLabelNormalColor;
                moneyTradeLabel.MarkAsChanged();
            }

            if (moneyTradeListener != null)
            {
                if (moneyTradeHoverHandler != null)
                    moneyTradeListener.onHover -= moneyTradeHoverHandler;
                if (moneyTradeClickHandler != null)
                    moneyTradeListener.onClick -= moneyTradeClickHandler;
                if (ownsMoneyTradeListener)
                    Destroy(moneyTradeListener);
            }

            if (moneyTradeNavigation != null)
            {
                if (ownsMoneyTradeNavigation)
                {
                    Destroy(moneyTradeNavigation);
                }
                else
                {
                    NavigationFocusField?.SetValue(moneyTradeNavigation, moneyTradeOriginalFocusCallback);
                    NavigationUnfocusField?.SetValue(moneyTradeNavigation, moneyTradeOriginalUnfocusCallback);
                    NavigationPressedField?.SetValue(moneyTradeNavigation, moneyTradeOriginalPressedCallback);
                }
            }
            if (ownsMoneyTradeAutoScroll && moneyTradeAutoScroll != null)
                Destroy(moneyTradeAutoScroll);

            if (moneyTradeCollider != null)
            {
                if (ownsMoneyTradeCollider)
                {
                    Destroy(moneyTradeCollider);
                }
                else
                {
                    moneyTradeCollider.enabled = moneyTradeColliderWasEnabled;
                    moneyTradeCollider.isTrigger = moneyTradeColliderWasTrigger;
                    moneyTradeCollider.size = moneyTradeColliderOriginalSize;
                    moneyTradeCollider.offset = moneyTradeColliderOriginalOffset;
                }
            }

            moneyTradeHitbox = null;
            moneyTradeLabel = null;
            moneyTradeCollider = null;
            ownsMoneyTradeCollider = false;
            moneyTradeListener = null;
            moneyTradeHoverHandler = null;
            moneyTradeClickHandler = null;
            ownsMoneyTradeListener = false;
            moneyTradeNavigation = null;
            ownsMoneyTradeNavigation = false;
            moneyTradeAutoScroll = null;
            ownsMoneyTradeAutoScroll = false;
            moneyTradeOriginalFocusCallback = null;
            moneyTradeOriginalUnfocusCallback = null;
            moneyTradeOriginalPressedCallback = null;
        }

        private void OpenMoneyOfferDialog(
            ulong expectedSessionId,
            CharacterHandleContinuation expectedActor)
        {
            ItemCountGUI picker = GUIElements.me?.item_count;
            if (!tradeBegun || !moneyTradingEnabled || !CanEditLocalOffer ||
                !TryResolveLocalTradeGuiCharacter(
                    expectedSessionId,
                    expectedActor,
                    "open money offer",
                    out WorldGameObject localPlayer) ||
                picker == null || picker.is_shown)
            {
                return;
            }

            Item player = localPlayer.data;
            int availableBronze = MoneyToBronze(player.money);
            int maximumBronze = ClampMoneyBronze(
                (long)availableBronze + localMoneyOfferBronze);
            if (maximumBronze <= 0)
            {
                GUIElements.me?.dialog?.OpenOK("You have no money to offer.");
                return;
            }

            if (moneyTradeLabel != null)
            {
                moneyTradeLabel.color = moneyLabelNormalColor;
                moneyTradeLabel.MarkAsChanged();
            }
            tradeGui?.button_tips?.Deactivate<ButtonTipsStr>();
            picker.Open(
                "flesh",
                0,
                maximumBronze,
                delegate(int amountBronze)
                {
                    SetLocalMoneyOffer(
                        expectedSessionId,
                        expectedActor,
                        amountBronze);
                },
                1,
                BronzeToMoney);

            BaseItemCellGUI itemGui = ItemCountItemGuiField?.GetValue(picker) as BaseItemCellGUI;
            if (itemGui != null)
            {
                itemGui.DrawIcon("icon_copper", true, true);
                itemGui.interaction_enabled = false;
                ConfigureMoneyPickerIcon(itemGui.container?.icon);
                if (itemGui.item_name != null)
                    itemGui.item_name.text = "Money";
            }
            picker.header_label.text = "Money offer";

            SmartSlider slider = ItemCountSliderField?.GetValue(picker) as SmartSlider;
            int initial = Mathf.Clamp(localMoneyOfferBronze, 0, maximumBronze);
            if (slider != null)
            {
                ConfigureMoneyPickerSlider(slider, maximumBronze);
                slider.Open(
                    initial,
                    0,
                    maximumBronze,
                    delegate(int amountBronze)
                    {
                        if (TryResolveLocalTradeGuiCharacter(
                                expectedSessionId,
                                expectedActor,
                                "draw money picker",
                                out WorldGameObject _))
                        {
                            DrawMoneyPickerValue(amountBronze);
                        }
                    },
                    true,
                    true,
                    1);
                slider.number_of_steps = 0;
                if (slider.min_counter != null)
                    slider.min_counter.text = "0";
                if (slider.max_counter != null)
                    slider.max_counter.text = "All";
            }
            DrawMoneyPickerValue(initial);

            picker.SetOnHide(delegate
            {
                RestoreMoneyPickerVisuals();
                if (tradeGui != null && tradeBegun && !closingTradeGui &&
                    TryResolveLocalTradeGuiCharacter(
                        expectedSessionId,
                        expectedActor,
                        "close money offer",
                        out WorldGameObject _))
                {
                    if (BaseGUI.for_gamepad)
                        tradeGui.button_tips.Activate<ButtonTipsStr>();
                    RedrawTradeGui();
                    if (BaseGUI.for_gamepad && tradeGui.gamepad_controller != null)
                    {
                        tradeGui.gamepad_controller.ReinitItems(true);
                        tradeGui.gamepad_controller.FocusOnFirstActive(-1);
                    }
                    TooltipsManager.Redraw();
                }
            }, true);
        }

        private void DrawMoneyPickerValue(int amountBronze)
        {
            ItemCountGUI picker = GUIElements.me?.item_count;
            if (picker?.price != null)
            {
                picker.price.text =
                    "Offer\n" + Trading.FormatMoney(
                        BronzeToMoney(amountBronze),
                        true,
                        true);
            }
        }

        private void SetLocalMoneyOffer(
            ulong expectedSessionId,
            CharacterHandleContinuation expectedActor,
            int amountBronze)
        {
            if (!tradeBegun || !moneyTradingEnabled || !CanEditLocalOffer ||
                !TryResolveLocalTradeGuiCharacter(
                    expectedSessionId,
                    expectedActor,
                    "set money offer",
                    out WorldGameObject localPlayer) ||
                !ValidateMoneyOffer(amountBronze))
            {
                return;
            }

            Item player = localPlayer.data;
            int availableBronze = ClampMoneyBronze(
                (long)MoneyToBronze(player.money) + localMoneyOfferBronze);
            amountBronze = Mathf.Clamp(amountBronze, 0, availableBronze);
            player.money = BronzeToMoney(availableBronze - amountBronze);
            localMoneyOfferBronze = amountBronze;
            Sounds.PlaySound("item_put", null, false, 0f);
            SendLocalOffer();
            RedrawTradeGui();
        }

        private void ConfigureMoneyPickerIcon(UI2DSprite icon)
        {
            moneyPickerIcon = icon;
            if (moneyPickerIcon == null)
                return;

            moneyPickerIconOriginalWidth = moneyPickerIcon.width;
            moneyPickerIconOriginalHeight = moneyPickerIcon.height;

            const int maxIconSize = 28;
            float width = moneyPickerIcon.sprite2D?.rect.width ?? maxIconSize;
            float height = moneyPickerIcon.sprite2D?.rect.height ?? maxIconSize;
            float scale = maxIconSize / Mathf.Max(1f, Mathf.Max(width, height));
            moneyPickerIcon.width = Mathf.Max(1, Mathf.RoundToInt(width * scale));
            moneyPickerIcon.height = Mathf.Max(1, Mathf.RoundToInt(height * scale));
            moneyPickerIcon.MarkAsChanged();
        }

        private void ConfigureMoneyPickerSlider(SmartSlider slider, int maximumBronze)
        {
            moneyPickerSlider = slider;
            moneyPickerSliderOriginalAutoSteps = slider.auto_steps;
            slider.auto_steps = false;

            moneyPickerMinCounter = slider.min_counter;
            moneyPickerMaxCounter = slider.max_counter;
            moneyPickerMinCounterOriginalText = moneyPickerMinCounter?.text;
            moneyPickerMaxCounterOriginalText = moneyPickerMaxCounter?.text;

            moneyPickerTrack = slider.GetComponentInChildren<UISlider>(true);
            moneyPickerInput = slider.GetComponentInChildren<UIInput>(true);
            if (moneyPickerInput != null)
            {
                moneyPickerInputOriginalCharacterLimit = moneyPickerInput.characterLimit;
                moneyPickerInputOriginalValidation = moneyPickerInput.validation;
                moneyPickerInput.characterLimit = Math.Max(
                    9,
                    maximumBronze.ToString().Length);
                moneyPickerInput.validation = UIInput.Validation.Integer;
            }
            else
            {
                CoopMod.Logger.LogWarning("[Trade] Money picker input field was not found");
            }

            if (moneyPickerTrack != null)
            {
                UIWidget background = ProgressBarBackgroundField?.GetValue(moneyPickerTrack) as UIWidget;
                UIWidget rootWidget = slider.GetComponent<UIWidget>();
                int width = Math.Max(120, background?.width ?? rootWidget?.width ?? 120);
                int height = Math.Max(28, (background?.height ?? rootWidget?.height ?? 8) + 16);

                moneyPickerExpandedCollider = slider.gameObject.AddComponent<BoxCollider2D>();
                moneyPickerExpandedCollider.isTrigger = true;
                moneyPickerExpandedCollider.size = new Vector2(width, height);
                if (background != null)
                {
                    Vector3 center = slider.transform.InverseTransformPoint(
                        background.transform.position);
                    moneyPickerExpandedCollider.offset = new Vector2(center.x, center.y);
                }

                CoopMod.Logger.LogInfo(
                    $"[Trade] Money slider configured (range=0..{maximumBronze}, " +
                    $"hitbox={width}x{height}, inputLimit={moneyPickerInput?.characterLimit ?? 0})");
            }
            else
            {
                CoopMod.Logger.LogWarning("[Trade] Money picker slider component was not found");
            }
        }

        private void RestoreMoneyPickerVisuals()
        {
            if (moneyPickerIcon != null)
            {
                moneyPickerIcon.width = moneyPickerIconOriginalWidth;
                moneyPickerIcon.height = moneyPickerIconOriginalHeight;
                moneyPickerIcon.MarkAsChanged();
            }
            if (moneyPickerSlider != null)
                moneyPickerSlider.auto_steps = moneyPickerSliderOriginalAutoSteps;
            if (moneyPickerInput != null)
            {
                moneyPickerInput.characterLimit = moneyPickerInputOriginalCharacterLimit;
                moneyPickerInput.validation = moneyPickerInputOriginalValidation;
            }
            if (moneyPickerExpandedCollider != null)
                Destroy(moneyPickerExpandedCollider);
            if (moneyPickerMinCounter != null)
                moneyPickerMinCounter.text = moneyPickerMinCounterOriginalText;
            if (moneyPickerMaxCounter != null)
                moneyPickerMaxCounter.text = moneyPickerMaxCounterOriginalText;

            moneyPickerIcon = null;
            moneyPickerSlider = null;
            moneyPickerTrack = null;
            moneyPickerInput = null;
            moneyPickerExpandedCollider = null;
            moneyPickerMinCounter = null;
            moneyPickerMaxCounter = null;
            moneyPickerMinCounterOriginalText = null;
            moneyPickerMaxCounterOriginalText = null;
        }

        private static string FormatTradeMoneyOffer(int moneyBronze)
        {
            return Trading.FormatMoney(
                BronzeToMoney(moneyBronze),
                true,
                true);
        }

        private static float SanitizeMoney(float value)
        {
            return float.IsNaN(value) || float.IsInfinity(value)
                ? 0f
                : value;
        }

        private static int MoneyToBronze(float value)
        {
            value = SanitizeMoney(value);
            if (value <= 0f)
                return 0;
            return ClampMoneyBronze((long)Math.Round(
                (double)value * 100.0,
                MidpointRounding.AwayFromZero));
        }

        private static float BronzeToMoney(int amountBronze)
        {
            return ClampMoneyBronze(amountBronze) / 100f;
        }

        private static int ClampMoneyBronze(long amountBronze)
        {
            if (amountBronze <= 0L)
                return 0;
            return amountBronze >= MaxMoneyOfferBronze
                ? MaxMoneyOfferBronze
                : (int)amountBronze;
        }

        private void ApplyTradePanelHeads()
        {
            if (tradeGui?.player_panel?.spr_head == null ||
                tradeGui.vendor_panel?.spr_head == null)
            {
                return;
            }

            Sprite defaultPlayerHead =
                EasySpritesCollection.GetSprite("000_hed_down", false, "");
            tradeGui.player_panel.spr_head.sprite2D = defaultPlayerHead;

            WorldGameObject remote =
                OnlineCoopManager.Instance?.GetRemotePlayer(localPartner);
            Sprite remoteHead = remote?.GetHeadSprite();

            // Network player proxies do not carry a SkinPreset id, so the
            // vanilla GetHeadSprite path returns null for them. Both players
            // use the keeper base head; synchronized cosmetics are material
            // tints and do not provide an alternate portrait sprite.
            tradeGui.vendor_panel.spr_head.sprite2D = remoteHead ?? defaultPlayerHead;
            FindTradeReadyFrames();
        }

        private void ConfigureTradeOfferMoneyLabel(UILabel label)
        {
            if (tradeOfferMoneyLabel == label)
                return;

            RestoreTradeOfferMoneyLabel();
            tradeOfferMoneyLabel = label;
            tradeOfferMoneyOriginalOverflow = label.overflowMethod;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
        }

        private void RestoreTradeOfferMoneyLabel()
        {
            if (tradeOfferMoneyLabel != null)
                tradeOfferMoneyLabel.overflowMethod = tradeOfferMoneyOriginalOverflow;
            tradeOfferMoneyLabel = null;
        }

        private void FindTradeReadyFrames()
        {
            if (tradeReadyFrameLookupAttempted)
                return;
            if (tradeGui?.player_panel?.spr_head == null ||
                tradeGui.vendor_panel?.spr_head == null)
            {
                return;
            }
            tradeReadyFrameLookupAttempted = true;

            localTradeReadyFrame = FindPortraitFrame(tradeGui, tradeGui.player_panel.spr_head);
            if (localTradeReadyFrame != null)
                localTradeReadyFrameOriginalColor = localTradeReadyFrame.color;

            remoteTradeReadyFrame = FindPortraitFrame(tradeGui, tradeGui.vendor_panel.spr_head);
            if (remoteTradeReadyFrame != null)
                remoteTradeReadyFrameOriginalColor = remoteTradeReadyFrame.color;
        }

        private static UIWidget FindPortraitFrame(VendorGUI gui, UI2DSprite head)
        {
            if (gui == null || head == null)
                return null;

            UIWidget exactMatch = null;
            string exactMatchName = string.Empty;
            float exactMatchScore = float.MaxValue;
            UIWidget fallback = null;
            string fallbackName = string.Empty;
            float fallbackScore = float.MaxValue;
            Vector3 headPosition = gui.transform.InverseTransformPoint(head.transform.position);
            UIWidget[] widgets = gui.GetComponentsInChildren<UIWidget>(true);
            for (int i = 0; i < widgets.Length; i++)
            {
                UIWidget candidate = widgets[i];
                if (candidate == null || candidate == head)
                {
                    continue;
                }

                Vector3 position = gui.transform.InverseTransformPoint(candidate.transform.position);
                float dx = Mathf.Abs(position.x - headPosition.x);
                float dy = Mathf.Abs(position.y - headPosition.y);
                string spriteName = GetWidgetSpriteName(candidate);
                string objectName = candidate.gameObject.name ?? string.Empty;

                // The silver semicircle around both vendor portraits is the
                // hud_head_back widget. It is not parented below InventoryPanelGUI
                // in every prefab variant, and its dimensions/pivot differ from the
                // face sprite. Match its identity before applying geometry filters.
                if (IsPortraitSurroundName(spriteName) ||
                    IsPortraitSurroundName(objectName))
                {
                    float identityScore = dx * dx + dy * dy;
                    if (identityScore < exactMatchScore)
                    {
                        exactMatch = candidate;
                        exactMatchName = spriteName;
                        exactMatchScore = identityScore;
                    }
                    continue;
                }

                if (!(candidate is UI2DSprite) && !(candidate is UISprite) ||
                    candidate.width < 25 || candidate.width > 180 ||
                    candidate.height < 25 || candidate.height > 180 ||
                    dx > 64f || dy > 64f)
                {
                    continue;
                }

                float sizePenalty = Mathf.Abs(candidate.width - 47) * 0.1f +
                                    Mathf.Abs(candidate.height - 51) * 0.1f;
                float score = dx * dx + dy * dy + sizePenalty;
                if (score >= fallbackScore)
                    continue;

                fallback = candidate;
                fallbackName = spriteName;
                fallbackScore = score;
            }

            UIWidget result = exactMatch ?? fallback;
            string resultName = exactMatch != null ? exactMatchName : fallbackName;
            if (result == null)
            {
                CoopMod.Logger.LogWarning(
                    $"[Trade] Could not identify the portrait surround for ready lighting " +
                    $"(head='{head.gameObject.name}', size={head.width}x{head.height})");
                return null;
            }

            CoopMod.Logger.LogInfo(
                $"[Trade] Ready light uses '{resultName}' on '{result.gameObject.name}' " +
                $"({result.width}x{result.height}, exact={exactMatch != null})");
            return result;
        }

        private static bool IsPortraitSurroundName(string name)
        {
            return !string.IsNullOrEmpty(name) &&
                   (string.Equals(name, "hud_head_back", StringComparison.OrdinalIgnoreCase) ||
                    name.IndexOf("hud_head_back", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string GetWidgetSpriteName(UIWidget widget)
        {
            if (widget is UI2DSprite sprite2D)
                return sprite2D.sprite2D?.name ?? sprite2D.gameObject.name;
            if (widget is UISprite atlasSprite)
                return !string.IsNullOrEmpty(atlasSprite.spriteName)
                    ? atlasSprite.spriteName
                    : atlasSprite.gameObject.name;
            return widget?.gameObject?.name ?? string.Empty;
        }

        private void UpdateTradeReadyIndicators()
        {
            FindTradeReadyFrames();
            SetPortraitReadyLight(
                localTradeReadyFrame,
                localTradeReadyFrameOriginalColor,
                localReady);
            SetPortraitReadyLight(
                remoteTradeReadyFrame,
                remoteTradeReadyFrameOriginalColor,
                remoteReady);
        }

        private static void SetPortraitReadyLight(
            UIWidget frame,
            Color originalColor,
            bool ready)
        {
            if (frame == null)
                return;

            frame.color = ready
                ? new Color(1f, 0.72f, 0.22f, originalColor.a)
                : originalColor;
            frame.MarkAsChanged();
        }

        private void RemoveTradeReadyIndicators()
        {
            SetPortraitReadyLight(
                localTradeReadyFrame,
                localTradeReadyFrameOriginalColor,
                false);
            SetPortraitReadyLight(
                remoteTradeReadyFrame,
                remoteTradeReadyFrameOriginalColor,
                false);
            localTradeReadyFrame = null;
            remoteTradeReadyFrame = null;
            tradeReadyFrameLookupAttempted = false;
        }

        private static List<string> SerializeOffer(Item root)
        {
            var result = new List<string>();
            if (root?.inventory == null)
                return result;
            for (int i = 0; i < root.inventory.Count && i < OfferSlots; i++)
            {
                if (!NativeItemStateBoundary.TrySerialize(root.inventory[i],
                        ItemOwnershipContext.SteamIdCharacterState, out string json, out string error))
                    throw new InvalidDataException(error);
                result.Add(json);
            }
            return result;
        }

        private static bool ReplaceOfferRoot(Item root, List<string> offer, Func<bool> isCurrent)
        {
            // Fail closed: the mirror of the partner's offer is replaced only while the session is current.
            if (root == null || isCurrent == null || !isCurrent())
                return false;
            root.inventory.Clear();
            for (int i = 0; i < offer.Count; i++)
            {
                Item item = DeserializeItem(offer[i]);
                if (item != null)
                    root.inventory.Add(item);
            }
            return true;
        }

        private static Item DeserializeItem(string json)
        {
            try
            {
                if (!BoundedItemJson.TryDeserialize(
                        json,
                        emptyCreatesDefaultItem: false,
                        ownershipContext:
                            ItemOwnershipContext.SteamIdCharacterState,
                        out Item item,
                        out string _))
                {
                    return null;
                }
                if (item == null || item.IsEmpty())
                    return null;
                item.equipped_as = ItemDefinition.EquipmentType.None;
                return item;
            }
            catch
            {
                return null;
            }
        }

        private static bool ValidateOffer(List<string> offer)
        {
            if (offer == null || offer.Count > OfferSlots)
                return false;
            int total = 0;
            for (int i = 0; i < offer.Count; i++)
            {
                string json = offer[i] ?? string.Empty;
                total += json.Length;
                if (json.Length == 0 || json.Length > MaxItemJsonLength ||
                    total > MaxOfferJsonLength || DeserializeItem(json) == null)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool ValidateMoneyOffer(int amountBronze)
        {
            return amountBronze >= 0 && amountBronze <= MaxMoneyOfferBronze;
        }

        private static bool ValidateInventorySnapshot(string inventoryJson)
        {
            return !string.IsNullOrEmpty(inventoryJson) &&
                   inventoryJson.Length <= MaxInventoryJsonLength &&
                   DeserializeItem(inventoryJson) != null;
        }

        private static string ReadInventorySnapshot(ref MsgReader reader)
        {
            string inventoryJson = reader.ReadString();
            if (!ValidateInventorySnapshot(inventoryJson))
                throw new InvalidOperationException("Trade inventory snapshot is invalid.");
            return inventoryJson;
        }

        private static List<string> ReadOffer(ref MsgReader reader)
        {
            int count = reader.ReadByte();
            if (count > OfferSlots)
                throw new InvalidOperationException("Trade offer has too many slots.");
            var offer = new List<string>(count);
            int total = 0;
            for (int i = 0; i < count; i++)
            {
                string json = reader.ReadString();
                total += json.Length;
                if (json.Length > MaxItemJsonLength || total > MaxOfferJsonLength)
                    throw new InvalidOperationException("Trade offer payload is too large.");
                offer.Add(json);
            }
            return offer;
        }

        private static int ReadMoneyOffer(ref MsgReader reader)
        {
            if (reader.Remaining < sizeof(int))
                throw new InvalidOperationException("Trade money offer is truncated.");
            return reader.ReadInt32();
        }

        private void RequireTradeFrameEnd(
            ref MsgReader reader, ActorOperationSessionBinding binding, TradePhase phase)
        {
            if (reader.Remaining != 0)
                throw new InvalidOperationException("Trade frame has unsupported trailing data.");
            if (!IsCurrentTradeSession(binding) || !PlayerTradeWireCodec.EnsureWireFieldCoverage() ||
                !PlayerTradeBodyCodec.EnsureFieldCoverage((byte)phase))
                throw new InvalidOperationException("The trade record schema or application session changed during decoding.");
        }

        private static byte ReadProtocolVersion(ref MsgReader reader)
        {
            return reader.Remaining > 0 ? reader.ReadByte() : (byte)1;
        }

        private static void WriteOffer(MsgWriter writer, List<string> offer)
        {
            writer.Write((byte)offer.Count);
            for (int i = 0; i < offer.Count; i++)
                writer.Write(offer[i]);
        }

        // Every direction, including the host's own participation, uses the
        // same bounded envelope and dispatcher. The caller supplies the binding
        // captured with its payload; a late callback may never adopt a new epoch.
        private bool SendTradeFrame(
            ActorOperationSessionBinding binding,
            TradePhase phase,
            bool fromHost,
            CSteamID target,
            Action<MsgWriter> writePayload)
        {
            try
            {
                if (!PlayerTradeWireCodec.EnsureWireFieldCoverage() || !PlayerTradeBodyCodec.EnsureFieldCoverage((byte)phase) ||
                    !IsCurrentTradeSession(binding) || target == CSteamID.Nil ||
                    !IsCurrentLobbyMember(target) ||
                    (fromHost && binding.Role != ActorOperationSessionRole.Host) ||
                    (!fromHost && target.m_SteamID != binding.HostSteamId) ||
                    !PlayerTradeWireCodec.TryEncode(
                        (byte)phase, fromHost, binding.LobbyId, binding.HostSteamId,
                        binding.Epoch, out byte[] header))
                    return false;

                using (var writer = new MsgWriter(Op.PlayerTrade, 512))
                {
                    writer.WriteRaw(header);
                    writePayload(writer);
                    if (writer.Length > PlayerTradeWireCodec.MaxFrameBytes ||
                        !IsCurrentTradeSession(binding) ||
                        !PlayerTradeWireCodec.EnsureWireFieldCoverage())
                        return false;
                    byte[] frame = writer.ToArray();
                    int bodyOffset = 1 + PlayerTradeWireCodec.HeaderBytes;
                    if (!PlayerTradeBodyCodec.TryValidate((byte)phase, fromHost, frame, bodyOffset, frame.Length - bodyOffset))
                        return false;
                    if (target.m_SteamID == binding.LocalActorSteamId)
                    {
                        if (binding.Role != ActorOperationSessionRole.Host)
                            return false;
                        var reader = new MsgReader(frame, frame.Length);
                        DispatchTradeMessage(
                            new CSteamID(binding.LocalActorSteamId), ref reader,
                            allowHostLoopback: true);
                        return true;
                    }
                    // Do not resolve the host again through SendToHost: the
                    // destination must be the host captured in this envelope.
                    return SteamP2PManager.Instance?.SendBinary(target, frame) == true;
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[Trade] Bound trade frame could not be sent: " + ex.Message);
                return false;
            }
        }

        private void SendRequest(
            CSteamID target, ulong sessionId, ActorOperationSessionBinding binding)
        {
            if (binding == null)
                return;
            SendTradeFrame(binding, TradePhase.Request, false, new CSteamID(binding.HostSteamId), writer =>
            {
                writer.Write(target.m_SteamID);
                writer.Write(sessionId);
                writer.Write(TradeProtocolVersion);
            });
        }

        private void SendParticipantPhase(
            TradePhase phase, ulong sessionId, ActorOperationSessionBinding binding)
        {
            if (binding == null || (phase != TradePhase.Accept && phase != TradePhase.Decline))
                return;
            SendTradeFrame(binding, phase, false, new CSteamID(binding.HostSteamId), writer =>
            {
                writer.Write(sessionId);
                if (phase == TradePhase.Accept)
                    writer.Write(TradeProtocolVersion);
            });
        }

        private void SendOffer(
            ulong sessionId,
            int revision,
            string inventoryJson,
            List<string> offer,
            int moneyOfferBronze,
            ActorOperationSessionBinding binding)
        {
            if (binding == null)
                return;
            SendTradeFrame(binding, TradePhase.Offer, false, new CSteamID(binding.HostSteamId), writer =>
            {
                writer.Write(sessionId);
                writer.Write(revision);
                writer.Write(inventoryJson);
                WriteOffer(writer, offer);
                writer.Write(moneyOfferBronze);
            });
        }

        private bool SendReady(
            ulong sessionId, int sequence, int ownRevision, int partnerRevision, bool ready,
            ActorOperationSessionBinding binding)
        {
            if (binding == null || !PlayerTradeReadinessCodec.TryEncodeRequest(
                    sessionId, sequence, ownRevision, partnerRevision, ready, out byte[] payload))
                return false;
            return SendTradeFrame(binding, TradePhase.Ready, false,
                new CSteamID(binding.HostSteamId), writer => writer.WriteRaw(payload));
        }

        private void SendCancel(
            ulong sessionId, string reason, ActorOperationSessionBinding binding)
        {
            if (binding == null || !SendTradeFrame(
                    binding, TradePhase.Cancel, false, new CSteamID(binding.HostSteamId), writer =>
                    {
                        writer.Write(sessionId);
                        writer.Write(BoundTradeReason(reason));
                    }))
                throw new InvalidOperationException("The bound trade cancellation could not be sent.");
        }

        // Phase A WP-14: the member's report that the host's cancellation of this trade has settled on this side. It is sent
        // only in the trade's own session. A report that is not sent leaves the host's fallback window in place.
        private void SendCancelSettled(ulong sessionId, ActorOperationSessionBinding binding)
        {
            if (binding == null || sessionId == 0 || !IsCurrentTradeSession(binding))
                return;
            if (!SendTradeFrame(binding, TradePhase.CancelSettled, false, new CSteamID(binding.HostSteamId),
                    writer => writer.Write(sessionId)))
                CoopMod.Logger.LogWarning("[Trade] Cancel settlement could not be sent; the host keeps its fallback window.");
        }

        private void SendCommitAck(LocalTradeCommit committed)
        {
            // Resume the receipt's actor and application namespace, not the
            // current trade's: ordinary cleanup may have opened another trade.
            if (committed == null || !IsCurrentTradeSession(committed.Binding) ||
                !committed.Receipt.IsApplied ||
                !SteamIdCharacterResolver.TryResume(
                    committed.Actor, out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle, out WorldGameObject _, out CharacterHandleFailure _) ||
                handle.SteamId != committed.Receipt.Recipient)
                return;
            ulong sessionId = committed.Receipt.SessionId;
            if (!SendTradeFrame(committed.Binding, TradePhase.CommitAck, false,
                    new CSteamID(committed.Binding.HostSteamId), writer => writer.Write(sessionId)))
                CoopMod.Logger.LogWarning("[Trade] Applied commit ACK could not be sent; its receipt is retained.");
        }

        private void DeliverInvite(
            CSteamID target, ulong sessionId, CSteamID inviter, ActorOperationSessionBinding binding)
        {
            if (!IsCurrentTradeSession(binding) ||
                !TryGetHostTradeHistory(out PlayerTradeTerminalHistory history) ||
                !SameTradeSession(hostTradeHistoryBinding, binding) ||
                !history.TryGet(sessionId, out PlayerTradeTerminalRecord record) || record.IsTerminal ||
                record.Invitee != target.m_SteamID || record.Inviter != inviter.m_SteamID)
                return;
            SendTradeFrame(binding, TradePhase.Invite, true, target, writer =>
            {
                writer.Write(sessionId);
                writer.Write(inviter.m_SteamID);
            });
        }

        private void DeliverBegin(
            CSteamID target,
            ulong sessionId,
            CSteamID partner,
            bool enableMoneyTrading,
            ActorOperationSessionBinding binding)
        {
            // A synchronous first Begin may close the coordinator. Do not let
            // the second delivery open escrow after its recorded cancellation.
            if (!IsCurrentTradeSession(binding) ||
                !TryGetHostTradeHistory(out PlayerTradeTerminalHistory history) ||
                !SameTradeSession(hostTradeHistoryBinding, binding) ||
                !history.TryGet(sessionId, out PlayerTradeTerminalRecord record) || record.IsTerminal ||
                !record.Includes(target.m_SteamID) || !record.Includes(partner.m_SteamID) ||
                target == partner || !hostTrades.TryGetValue(sessionId, out HostTrade trade) ||
                !IsCurrentHostTrade(trade) || !SameTradeSession(trade.Binding, binding) || !trade.Begun)
                return;
            SendTradeFrame(binding, TradePhase.Begin, true, target, writer =>
            {
                writer.Write(sessionId);
                writer.Write(partner.m_SteamID);
                writer.Write(enableMoneyTrading);
                writer.Write(TradeProtocolVersion);
            });
        }

        private void DeliverOffer(
            CSteamID target,
            ulong sessionId,
            int revision,
            string inventoryJson,
            List<string> offer,
            int moneyOfferBronze,
            ActorOperationSessionBinding binding)
        {
            SendTradeFrame(binding, TradePhase.Offer, true, target, writer =>
            {
                writer.Write(sessionId);
                writer.Write(revision);
                writer.Write(inventoryJson);
                WriteOffer(writer, offer);
                writer.Write(moneyOfferBronze);
            });
        }

        private void DeliverReadiness(HostTrade trade)
        {
            if (!IsCurrentHostTrade(trade))
                return;
            PlayerTradeReadyState inviterState = trade.Readiness.GetState(true);
            PlayerTradeReadyState inviteeState = trade.Readiness.GetState(false);
            DeliverReadinessState(trade.Inviter, inviterState, trade.Binding);
            DeliverReadinessState(trade.Invitee, inviteeState, trade.Binding);
        }

        private void DeliverReadinessState(
            CSteamID target, PlayerTradeReadyState state, ActorOperationSessionBinding binding)
        {
            if (!PlayerTradeReadinessCodec.TryEncodeState(state, out byte[] payload))
                return;
            SendTradeFrame(binding, TradePhase.Ready, true, target, writer => writer.WriteRaw(payload));
        }

        private void DeliverCancel(
            CSteamID target, ulong sessionId, string reason, ActorOperationSessionBinding binding)
        {
            SendTradeFrame(binding, TradePhase.Cancel, true, target, writer =>
            {
                writer.Write(sessionId);
                writer.Write(BoundTradeReason(reason));
            });
        }

        private void DeliverFrozenCommit(HostTrade trade, CSteamID target)
        {
            if (trade?.CommitSnapshot == null || !IsCurrentTradeSession(trade.Binding) ||
                !TryGetHostTradeHistory(out PlayerTradeTerminalHistory history) ||
                !SameTradeSession(hostTradeHistoryBinding, trade.Binding) ||
                !history.TryGet(trade.SessionId, out PlayerTradeTerminalRecord decision) ||
                !ReferenceEquals(decision.CommitSnapshot, trade.CommitSnapshot))
                return;
            DeliverHostTradeDecision(history, decision, target);
        }

        private void DeliverCommit(
            CSteamID target,
            ulong sessionId,
            int expectedRevision,
            List<string> incoming,
            int incomingMoneyBronze,
            ActorOperationSessionBinding binding)
        {
            // Phase A SAVECUT: noted before the send, since a local participant applies it synchronously.
            NoteCommitInTransit(target.m_SteamID, sessionId, incoming);
            SendTradeFrame(binding, TradePhase.Commit, true, target, writer =>
            {
                writer.Write(sessionId);
                writer.Write(expectedRevision);
                WriteOffer(writer, incoming);
                writer.Write(incomingMoneyBronze);
            });
        }

        private static ulong CreateSessionId(ulong localActorSteamId)
        {
            ulong id = (ulong)DateTime.UtcNow.Ticks ^ localActorSteamId;
            return id == 0 ? 1UL : id;
        }

        private static bool IsCurrentLobbyMember(CSteamID player)
        {
            CSteamID lobby = SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobby == CSteamID.Nil || player == CSteamID.Nil)
                return false;
            int count = SteamMatchmaking.GetNumLobbyMembers(lobby);
            for (int i = 0; i < count; i++)
            {
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i) == player)
                    return true;
            }
            return false;
        }

        private bool TryCaptureLocalCharacter(
            string operation,
            out CharacterHandleContinuation continuation,
            out WorldGameObject localPlayer)
        {
            continuation = null;
            if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle handle,
                    out localPlayer,
                    out CharacterHandleFailure failure))
            {
                ReportCharacterBindingFailure(operation, failure);
                return false;
            }
            if (!SteamIdCharacterResolver.TryCapture(
                    handle,
                    out continuation,
                    out failure))
            {
                localPlayer = null;
                ReportCharacterBindingFailure(operation, failure);
                return false;
            }

            return true;
        }

        private bool TryResolveCurrentLocalCharacter(
            string operation,
            out WorldGameObject localPlayer)
        {
            if (SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle _,
                    out localPlayer,
                    out CharacterHandleFailure failure))
            {
                return true;
            }

            ReportCharacterBindingFailure(operation, failure);
            return false;
        }

        private static bool TryGetCurrentLocalActorSteamId(
            out CSteamID localActor)
        {
            localActor = CSteamID.Nil;
            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _))
            {
                return false;
            }

            localActor = new CSteamID(handle.SteamId);
            return true;
        }

        private bool TryGetLocalTradeActorSteamId(out CSteamID localActor)
        {
            localActor = CSteamID.Nil;
            if (localCharacterActor == null)
            {
                ReportCharacterBindingFailure(
                    "resolve local trade sender",
                    CharacterHandleFailure.InvalidHandle);
                return false;
            }
            if (!SteamIdCharacterResolver.TryResume(
                    localCharacterActor,
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure failure))
            {
                ReportCharacterBindingFailure(
                    "resolve local trade sender",
                    failure);
                return false;
            }

            localActor = new CSteamID(handle.SteamId);
            return true;
        }

        private bool TryResolveLocalTradeCharacter(
            string operation,
            out WorldGameObject localPlayer)
        {
            return TryResolveLocalTradeCharacter(
                localSessionId,
                localCharacterActor,
                operation,
                out localPlayer);
        }

        private bool TryResolveLocalTradeCharacter(
            ulong expectedSessionId,
            CharacterHandleContinuation expectedActor,
            string operation,
            out WorldGameObject localPlayer)
        {
            localPlayer = null;
            if (!IsCurrentTradeSession(localTradeSessionBinding) || expectedSessionId == 0UL ||
                expectedSessionId != localSessionId ||
                expectedActor == null ||
                !object.ReferenceEquals(expectedActor, localCharacterActor))
            {
                ReportCharacterBindingFailure(
                    operation,
                    CharacterHandleFailure.AdmissionChanged);
                return false;
            }
            if (!SteamIdCharacterResolver.TryResume(
                    expectedActor,
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure failure) ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out localPlayer,
                    out failure))
            {
                localPlayer = null;
                ReportCharacterBindingFailure(operation, failure);
                return false;
            }

            return true;
        }

        // The owner's own escrow going back to the character it was taken from
        // after an unknown outcome. The lobby session may already be over: when
        // the host leaves, lobby ownership moves first and the strict resolver
        // above refuses every later trade operation. The keep therefore relies on
        // the trade's own captured identity: its session ID, its actor
        // continuation (still admission-checked by the character resolver, which
        // is only revoked later) and the very character root the escrow came from.
        // It authorizes nothing but this return.
        private bool TryResolveKeptEscrowCharacter(
            string operation,
            out WorldGameObject localPlayer)
        {
            localPlayer = null;
            if (localSessionId == 0UL || localCharacterActor == null ||
                localCharacterRoot == null)
            {
                ReportCharacterBindingFailure(
                    operation,
                    CharacterHandleFailure.AdmissionChanged);
                return false;
            }
            if (!SteamIdCharacterResolver.TryResume(
                    localCharacterActor,
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure failure) ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out localPlayer,
                    out failure))
            {
                localPlayer = null;
                ReportCharacterBindingFailure(operation, failure);
                return false;
            }
            if (!object.ReferenceEquals(localCharacterRoot, localPlayer.data))
            {
                localPlayer = null;
                ReportCharacterBindingFailure(
                    operation,
                    CharacterHandleFailure.LiveCharacterUnavailable);
                return false;
            }

            return true;
        }

        private bool TryResolveLocalTradeGuiCharacter(
            ulong expectedSessionId,
            CharacterHandleContinuation expectedActor,
            string operation,
            out WorldGameObject localPlayer)
        {
            if (!TryResolveLocalTradeCharacter(
                    expectedSessionId,
                    expectedActor,
                    operation,
                    out localPlayer))
            {
                return false;
            }
            if (localCharacterRoot == null ||
                !object.ReferenceEquals(localCharacterRoot, localPlayer.data))
            {
                localPlayer = null;
                ReportCharacterBindingFailure(
                    operation,
                    CharacterHandleFailure.LiveCharacterUnavailable);
                return false;
            }

            return true;
        }

        // Passive final barrier for the consent mutation. The actor/session
        // resolver is deliberately run before this check; no Steam query or
        // character resolver callback is introduced here.
        private bool IsLocalReadinessContextCurrent(
            ulong expectedSession,
            PlayerTradeReadinessGate expectedGate,
            PlayerTradeCancellationGate expectedCancellation,
            ActorOperationSessionBinding expectedBinding,
            CharacterHandleContinuation expectedActor,
            Item expectedCharacterRoot,
            WorldGameObject resolvedTarget,
            int expectedOwnRevision,
            int expectedPartnerRevision)
        {
            if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage() ||
                expectedSession == 0 || expectedBinding == null || expectedGate == null ||
                expectedCancellation == null || expectedActor == null || expectedCharacterRoot == null ||
                !object.ReferenceEquals(expectedCharacterRoot, resolvedTarget?.data) ||
                localSessionId != expectedSession || !tradeBegun || localCommitReceipt != null ||
                !object.ReferenceEquals(localReadiness, expectedGate) ||
                !object.ReferenceEquals(localCancellation, expectedCancellation) ||
                !object.ReferenceEquals(localTradeSessionBinding, expectedBinding) ||
                !object.ReferenceEquals(localCharacterActor, expectedActor) ||
                !object.ReferenceEquals(localCharacterRoot, expectedCharacterRoot) ||
                localRevision != expectedOwnRevision || remoteRevision != expectedPartnerRevision ||
                !SameTradeSession(localTradeSessionBinding, expectedBinding) ||
                !IsPassiveTradeSessionCurrent(expectedBinding))
                return false;
            return true;
        }

        private void ReportCharacterBindingFailure(
            string operation,
            CharacterHandleFailure failure)
        {
            string key = operation + ":" + failure;
            if (reportedCharacterBindingFailures.Count >= 24 ||
                !reportedCharacterBindingFailures.Add(key))
            {
                return;
            }

            CoopMod.Logger.LogWarning(
                $"[Trade] Rejected {operation}: character binding {failure}");
        }

        private static bool ArePlayersNear(CSteamID a, CSteamID b, float maxDistance)
        {
            if (!TryGetPlayerPosition(a, out Vector3 aPos) ||
                !TryGetPlayerPosition(b, out Vector3 bPos))
            {
                return false;
            }
            Vector3 delta = aPos - bPos;
            return delta.x * delta.x + delta.y * delta.y <= maxDistance * maxDistance;
        }

        private static bool TryGetPlayerPosition(CSteamID player, out Vector3 position)
        {
            position = Vector3.zero;
            if (TryGetCurrentLocalActorSteamId(out CSteamID localActor) &&
                player == localActor)
            {
                if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                        out SteamIdCharacterHandle _,
                        out WorldGameObject localPlayer,
                        out CharacterHandleFailure _))
                {
                    return false;
                }
                position = localPlayer.transform.position;
                return true;
            }
            WorldGameObject remote = OnlineCoopManager.Instance?.GetRemotePlayer(player);
            if (remote == null)
                return false;
            position = remote.transform.position;
            return true;
        }

        // The partner's name for a notice only: a failed lookup never decides anything.
        private static string TryGetName(CSteamID player)
        {
            try
            {
                return GetName(player);
            }
            catch (Exception)
            {
                return "Player";
            }
        }

        private static string GetName(CSteamID player)
        {
            if (player == CSteamID.Nil)
                return "Player";
            string name = player == SteamUser.GetSteamID()
                ? SteamFriends.GetPersonaName()
                : SteamFriends.GetFriendPersonaName(player);
            return string.IsNullOrEmpty(name) ? "Player" : name;
        }

        private static void SetButtonLabel(UIButton button, string text)
        {
            if (button == null)
                return;
            UILabel[] labels = button.gameObject.GetComponentsInChildren<UILabel>(true);
            for (int i = 0; i < labels.Length; i++)
                labels[i].text = text;
        }

        private static void SetButtonEnabled(UIButton button, bool enabled)
        {
            if (button == null)
                return;
            UIButton[] buttons = button.gameObject.GetComponentsInChildren<UIButton>(true);
            for (int i = 0; i < buttons.Length; i++)
            {
                buttons[i].isEnabled = enabled;
                buttons[i].SetState(
                    enabled ? UIButtonColor.State.Normal : UIButtonColor.State.Disabled,
                    true);
            }
        }
    }
}
