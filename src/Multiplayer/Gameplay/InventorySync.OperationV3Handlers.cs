using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private const byte ChestMoveRequest = 1;
        private const byte ChestMoveResult = 2;
        private const byte PersonalUseRequest = 3;
        private const byte PersonalUseDecision = 4;
        private const byte PersonalInventoryCheckpoint = 5;
        private const byte PersonalInventoryCheckpointAck = 6;
        private const byte ChestMoveResultAck = 7;
        private const float EchoSuppressSeconds = 0.45f;
        private const float PersonalUseTimeoutSeconds = 10f;
        private const float PersonalUseRequestRetrySeconds = 1f;
        private const float PersonalUseApplyRetrySeconds = 0.5f;
        private const float PersonalCheckpointAckTimeoutSeconds = 2f;
        private const int MaxPersonalCheckpointRetries = 3;
        // After the quick resends: how often an unacknowledged checkpoint goes again.
        private const float PersonalCheckpointResendSeconds = 15f;
        private const int MaxPersonalSecondaryItems = 256;
        private const int MaxPersonalItemPathDepth = 4;
        private const int MaxPersonalUseDecisionReceipts = 4096;
        private const int MaxPersonalUseDecisionReceiptsPerActor = 1024;
        private const int MaxNestedChestCustodyDocuments = 8192;
        private const int MaxNestedChestWithdrawalReceipts = 4096;
        private const int MaxNestedChestCustodyShellSourceBytes = 8 * 1024 * 1024;
        private const int MaxBagAcquisitionWitnessReceipts = 4096;
        private const int MaxUnconfirmedBagAcquisitionReports = 4;
        private const float BagAcquisitionReportRetrySeconds = 3f;

        // How long a later move on the same chest is held back while the host's
        // verdict for an earlier one is outstanding. The earlier move is never
        // settled by the clock: past the bound it only stops holding back.
        private const float ChestMoveVerdictWaitSeconds = 10f;
        private const float ChestMoveRefusalFeedbackSeconds = 2f;

        // What this client's player is told when the host rejects their own
        // chest move. The text is fixed and local: the host's reason string
        // goes to the log only and is never shown.
        private const string ChestMoveHostRejectionChatLine =
            "The host did not accept that chest move. " +
            "Your items are back where they were.";
        private const string ChestMoveHostRejectionBubbleText = "Not accepted";

        private readonly Dictionary<long, uint> chestRevisions =
            new Dictionary<long, uint>();
        private readonly Dictionary<uint, ChestMoveCapture> pendingChestMoves =
            new Dictionary<uint, ChestMoveCapture>();
        private readonly HashSet<string> processedChestOperations =
            new HashSet<string>();
        private readonly HashSet<string> uncertainChestOperations =
            new HashSet<string>();
        private readonly Dictionary<ulong, RemotePersonalInventoryCheckpoint>
            remotePersonalInventoryCheckpoints =
                new Dictionary<ulong, RemotePersonalInventoryCheckpoint>();
        private readonly Dictionary<uint, LocalNestedWithdrawalReceipt>
            localNestedWithdrawalReceipts =
                new Dictionary<uint, LocalNestedWithdrawalReceipt>();
        private readonly Dictionary<ulong, NestedChestCustodyState>
            nestedChestCustodyByActor =
                new Dictionary<ulong, NestedChestCustodyState>();
        private readonly Dictionary<ulong, PersonalUseReservation>
            personalUseReservations = new Dictionary<ulong, PersonalUseReservation>();
        private readonly Dictionary<string, PersonalUseDecisionReceipt>
            personalUseDecisionReceipts =
                new Dictionary<string, PersonalUseDecisionReceipt>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> hostBaselineWgoFingerprints =
            new Dictionary<string, string>();
        private readonly HashSet<string> reportedCharacterHandleFailures =
            new HashSet<string>(StringComparer.Ordinal);

        private float suppressSendUntil;
        private uint nextChestOperationId;
        private int chestMoveCaptureDepth;
        private uint nextPersonalUseOperationId;
        private bool personalUseOperationIdExhaustionReported;
        private PendingPersonalUse pendingPersonalUse;
        private CharacterHandleContinuation personalInventoryActor;
        private ApprovedPersonalUseToken approvedPersonalUseToken;
        private uint lastAcknowledgedPersonalInventoryRevision;
        private uint personalInventoryCheckpointInFlightRevision;
        private bool personalInventoryCheckpointDirty;
        private object personalInventoryCheckpointDirtyGeneration = new object();
        private LocalOperationAuthority personalInventoryCheckpointAuthority;
        private bool personalInventorySchemaRefusalReported;
        private byte[] personalInventoryCheckpointInFlightPayload;
        // Exact frozen body acknowledged most recently. A nested deposit may
        // name this revision only if its current source root still matches.
        private byte[] personalInventoryLastAcknowledgedPayload;
        private Item[] personalInventoryCheckpointInFlightPrimaryRoots;
        private Item[] personalInventoryCheckpointInFlightSecondaryRoots;
        private Item[] personalInventoryLastAcknowledgedPrimaryRoots;
        private Item[] personalInventoryLastAcknowledgedSecondaryRoots;
        private ActorOperationSessionBinding personalInventoryLastAcknowledgedSession;
        private CharacterHandleContinuation personalInventoryLastAcknowledgedActor;
        private uint personalInventoryLastAcknowledgedRootsRevision;
        private float personalInventoryCheckpointSentAt;
        private int personalInventoryCheckpointRetryCount;
        private bool personalInventoryCheckpointRetryExhausted;
        // Keyed open-window refreshes queued by canonical changes; flushed once per frame.
        private readonly AffectedViewRefreshSet affectedViews = new AffectedViewRefreshSet();
        // The window seam. The mod installs the game implementation; harnesses keep the inert default.
        internal IAffectedViewWindows AffectedWindows = new InertAffectedViewWindows();

        // Queues a refresh for the window currently open for this key. Nothing is queued
        // when no matching window is open.
        internal bool QueueAffectedViewIfOpen(AffectedViewKind kind, long targetId)
        {
            IAffectedViewWindows windows = AffectedWindows;
            if (windows == null) return false;
            var key = new AffectedViewKey(kind, targetId);
            return affectedViews.Queue(key, windows.OpenWindow(key), windows.LocalActor());
        }

        internal long TestFirstAffectedViewTarget(AffectedViewKind kind) => affectedViews.FirstTargetOf(kind);

        internal sealed class ChestMoveCapture
        {
            public InventorySync OwnerSync;
            public LocalOperationAuthority LocalAuthority;
            public LocalOperationInvocation LocalInvocation;
            public object CaptureResetIncarnation;
            public bool Completed;
            public ChestGUI Gui;
            public WorldGameObject Chest;
            public ChestResultTargetPin ChestTargetPin;
            public Item ChestData;
            public List<Item> ChestPrimaryItems;
            public List<Item> ChestSecondaryItems;
            public MultiInventory PlayerGuiInventory;
            public MultiInventory ChestGuiInventory;
            public List<Inventory> PlayerGuiInventoryList;
            public List<Inventory> ChestGuiInventoryList;
            public Inventory[] PlayerGuiInventories;
            public Inventory[] ChestGuiInventories;
            public Item[] PlayerGuiRoots;
            public Item[] ChestGuiRoots;
            public List<Item>[] PlayerGuiPrimaryLists;
            public List<Item>[] PlayerGuiSecondaryLists;
            public List<Item>[] ChestGuiPrimaryLists;
            public List<Item>[] ChestGuiSecondaryLists;
            public InventoryPanelGUI SourcePanel;
            public Item SelectedItem;
            public Item FromBag;
            public long ChestUniqueId;
            public string ChestObjId;
            public string ChestCustomTag;
            public InventorySnapshotV2Codec.Vector3Value ChestPosition;
            public uint OperationId;
            public uint ExpectedRevision;
            public string ExpectedToken;
            public string ItemJson;
            public string ItemId;
            public byte NestedPersonalSourceKind;
            public uint NestedPersonalCheckpointRevision;
            public bool NestedPersonalRootSecondary;
            public ushort NestedPersonalRootIndex;
            public byte[] NestedPersonalPathListKinds;
            public ushort[] NestedPersonalPathIndices;
            public uint NestedPersonalWithdrawalReceiptOperationId;
            public int RequestedCount;
            public int BeforeCount;
            public bool RequestedToChest;
            public bool AfterCountGui;
            public bool RequestMayHaveBeenSent;
            public bool RequestQuarantined;
            public bool NativeCallStarted;
            public bool NestedItemMove;
            public bool NestedDepositDeferred;
            // Set immediately after a whole nested item tree is moved between
            // this actor's personal inventory and a campaign chest. The move
            // remains an unsettled personal delta until its host verdict is
            // applied (or a rejection rollback finishes).
            public bool NestedPersonalDeltaApplied;
            public NestedChestItemMovePlan NestedMovePlan;
            public bool ResultRollbackStarted;
            public bool ResultRollbackApplied;

            // Realtime at registration. A later move on the same chest is held
            // back only while this verdict wait is younger than
            // ChestMoveVerdictWaitSeconds.
            public float VerdictWaitStartedAt;
            public bool VerdictOverdueReported;

            // The host's authenticated verdict for this exact pending move. It
            // is recorded before any settlement step can fail, so a reset never
            // reverses a delta the host accepted and never keeps one it rejected.
            public bool VerdictReceived;
            public bool VerdictAccepted;

            // A reset already reported that this move was left unreversed, so
            // later resets do not repeat the error.
            public bool ResetFailureReported;
            public CharacterHandleContinuation Actor;
            public Item PlayerData;
            public List<Item> PlayerPrimaryItems;
            public List<Item> PlayerSecondaryItems;
            public GameSave PlayerSave;
            public string[] PlayerEquippedArray;
            public List<PersonalItemState> PlayerItemsBefore;
            public List<PersonalItemState> PlayerItemsAfter;
            public string[] PlayerEquippedItemsBefore;
            public string[] PlayerEquippedItemsAfter;

            // WP-8 (decision 28): this client's admitted campaign head, captured when the move begins. Null when no typed
            // campaign was bound at that point (the trade precedent). Checked before the native move, before the send and
            // again at result apply. It proves only this client's view of the head.
            public CampaignOperationBinding AdmittedCampaignBinding;
        }

        internal sealed class PersonalItemState
        {
            public Item Reference;
            public Item ParentReference;
            public string ItemId;
            public string Json;
            public int Value;
            public ItemDefinition.EquipmentType EquippedAs;
            public bool InSecondaryInventory;
        }

        private sealed class PendingPersonalUse
        {
            public uint OperationId;
            public ulong HostSteamId;
            public CharacterActorContext Actor;
            public LocalOperationAuthority LocalAuthority;
            public string ItemId;
            public CharacterItemPath ItemPath;
            public CharacterItemPath UseFromBagPath;
            public Vector3? EffectBubblePosition;
            public float SentAt;
            public uint BaselineRevision;
            public bool RequestSent;
            public float LastRequestSentAt;
            public int RequestAttempts;
            public bool DecisionReceived;
            public bool Accepted;
            public string DecisionReason;
            public float DecisionReceivedAt;
            public bool VanillaInvocationStarted;
            public bool VanillaInvocationReturned;
            public bool VanillaCapabilityConsumed;
            public float VanillaInvocationStartedAt;
            public uint PostUseCheckpointRevision;
            public float LastApplyAttemptAt;
            public int ApplyAttempts;
            public bool ResponseTimeoutReported;
            public bool ReconciliationTimeoutReported;
            public string LastRetainedFailure;
        }

        private sealed class ApprovedPersonalUseToken
        {
            public uint OperationId;
            public SteamIdCharacterHandle Actor;
            public WorldGameObject Player;
            public Func<bool> IsCurrent;
            public Item Item;
            public Item UseFromBag;
            public CharacterItemPath ItemPath;
            public CharacterItemPath UseFromBagPath;
            public Vector3? EffectBubblePosition;
            public bool Consumed;
        }

        private struct CharacterItemPathSegment
        {
            public bool Secondary;
            public int Index;
        }

        private sealed class CharacterItemPath
        {
            public CharacterItemPathSegment[] Segments;
        }

        private sealed class PersonalUseReservation
        {
            public CharacterHandleContinuation Actor;
            public uint OperationId;
            public string ItemId;
            public int BeforeCount;
            public uint BaselineRevision;
            public float ExpiresAt;
        }

        private sealed class PersonalUseDecisionReceipt
        {
            public CharacterHandleContinuation Actor;
            public uint OperationId;
            public uint CheckpointRevision;
            public string ItemId;
            public bool Accepted;
            public string Reason;
        }

        private sealed class RemotePersonalInventoryCheckpoint
        {
            public CharacterHandleContinuation Actor;
            public ActorOperationSessionBinding Session;
            public uint Revision;
            public Item Inventory;
            public string InventoryJson;
            public List<string> SecondaryJson;
            public List<InventoryOperationV3Codec.PersonalBagAcquisitionWitness>
                BagAcquisitions = new List<InventoryOperationV3Codec.PersonalBagAcquisitionWitness>();
            public List<string> ConfirmedBagAcquisitionDropIds = new List<string>();
        }

        private sealed class LocalBagAcquisitionWitness
        {
            public string DropId;
            public CharacterHandleContinuation Actor;
            public ActorOperationSessionBinding Session;
            public Item Item;
            public string ItemJson;
            public string ShellJson;
            public bool RootSecondary;
            public ushort RootIndex;
            public int Reports;
            public float NextReportAt;
        }

        private sealed class LocalNestedWithdrawalReceipt
        {
            public uint OperationId;
            public CharacterHandleContinuation Actor;
            public ActorOperationSessionBinding Session;
            public Item Root;
            public string RootJson;
        }

        private sealed class NestedChestCustodyState
        {
            public CharacterHandleContinuation Actor;
            public ActorOperationSessionBinding Session;
            public uint CheckpointRevision;
            public bool BaselineSeeded;
            public bool Overflowed;
            public long MutationGeneration;
            public uint LastWithdrawalOperationId;
            public readonly Dictionary<string, int> AvailableDocuments =
                new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly HashSet<string> TouchedDocuments =
                new HashSet<string>(StringComparer.Ordinal);
            // A tree document changes when children move. Shell stock tracks
            // the exact intrinsic item with its child contents removed, so a
            // stale parent document cannot outlive the parent item itself.
            public readonly Dictionary<string, int> AvailableShells =
                new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly HashSet<string> TouchedShells =
                new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> ProtectedBagShellKeys =
                new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> SpentBagAcquisitionDropIds =
                new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> ConfirmedBagAcquisitionDropIds =
                new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> BagAcquisitionWitnessBindings =
                new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> DocumentShellKeys =
                new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly HashSet<string> RetiredCheckpointOccurrences =
                new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<uint, NestedChestWithdrawalReceipt> Withdrawals =
                new Dictionary<uint, NestedChestWithdrawalReceipt>();
            public readonly Dictionary<uint, NestedChestCustodyReservation> Reservations =
                new Dictionary<uint, NestedChestCustodyReservation>();
        }

        private sealed class NestedChestWithdrawalReceipt
        {
            public uint OperationId;
            public CharacterHandleContinuation Actor;
            public ActorOperationSessionBinding Session;
            public Item Root;
            public string RootJson;
            public readonly Dictionary<string, int> AvailableDocuments =
                new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> AvailableShells =
                new Dictionary<string, int>(StringComparer.Ordinal);
        }

        private sealed class NestedChestCustodyReservation
        {
            public uint OperationId;
            public NestedChestCustodyPlan Plan;
        }

        private sealed class NestedChestCustodyPlan
        {
            public NestedChestCustodyState State;
            public RemotePersonalInventoryCheckpoint Checkpoint;
            public NestedChestWithdrawalReceipt Receipt;
            public uint CheckpointRevision;
            public Dictionary<string, int> DebitDocuments;
            public Dictionary<string, int> DebitShells;
            public Dictionary<string, int> ProjectedAncestorDocuments;
            public Dictionary<string, string> ProjectedAncestorDocumentShellKeys;
            public Item SourceRoot;
            public Item SourceClone;
            public string SourceRootJson;
            public byte SourceKind;
            public uint ReceiptOperationId;
            public bool CheckpointOccurrence;
            public string SourceOccurrenceKey;
            public uint OperationId;
        }

        private sealed class NestedChestCheckpointOccurrence
        {
            public string Key;
            public string ItemJson;
            public string ShellKey;
        }

        private sealed class NestedChestCustodyCheckpointPlan
        {
            public ulong ActorSteamId;
            public ActorOperationSessionBinding Session;
            public CharacterHandleContinuation Actor;
            public PersonalCheckpointPin PreviousCheckpoint;
            public RemotePersonalInventoryCheckpoint Candidate;
            public NestedChestCustodyState PreviousState;
            public long PreviousGeneration;
            public bool PreviousOverflowed;
            public bool HadPreviousState;
            public bool ReadyToPublish;
            public bool BlockedByReservation;
            public NestedChestCustodyState NextState;
            public readonly List<string> ConfirmedBagDropIds = new List<string>();
            public readonly List<object> BagSettlementProofs = new List<object>();
            // Phase A item 6: the reserved vendor sales this plan's credit commits when it is published.
            public readonly List<object> SaleClaims = new List<object>();
        }

        private readonly Dictionary<string, LocalBagAcquisitionWitness>
            localBagAcquisitionWitnesses =
                new Dictionary<string, LocalBagAcquisitionWitness>(StringComparer.Ordinal);
        private List<LocalBagAcquisitionWitness>
            personalInventoryCheckpointInFlightBagAcquisitions =
                new List<LocalBagAcquisitionWitness>();

        private void HandleNestedChestDepositRequest(
            CSteamID senderID,
            InventoryOperationV3Codec.NestedChestDepositRequest request,
            OperationV3Lease lease)
        {
            if (request == null || lease == null ||
                lease.Subtype != InventoryOperationV3Codec.NestedChestDepositRequestSubtype ||
                !request.ToChest)
                return;
            var normalized = new InventoryOperationV3Codec.ChestMoveRequest
            {
                OperationId = request.OperationId,
                ExpectedRevision = request.ExpectedRevision,
                UniqueId = request.UniqueId,
                ObjId = request.ObjId,
                CustomTag = request.CustomTag,
                Position = request.Position,
                ExpectedToken = request.ExpectedToken,
                ToChest = true,
                Count = request.Count,
                ItemJson = request.ItemJson
            };
            HandleChestMoveRequest(senderID, normalized, lease, request);
        }

        private void HandleChestMoveRequest(
            CSteamID senderID,
            InventoryOperationV3Codec.ChestMoveRequest request,
            OperationV3Lease lease,
            InventoryOperationV3Codec.NestedChestDepositRequest nestedWitness = null,
            ChestResultTargetPin retainedTargetPin = null)
        {
            if (lease == null || !lease.LocalIsHost ||
                lease.Sender != senderID ||
                (nestedWitness == null
                    ? lease.Subtype != ChestMoveRequest
                    : lease.Subtype != InventoryOperationV3Codec.NestedChestDepositRequestSubtype) ||
                !IsOperationV3LeaseCurrent(lease))
                return;

            var identity = new InventoryWgoEntry
            {
                UniqueId = request.UniqueId,
                ObjId = request.ObjId ?? string.Empty,
                CustomTag = request.CustomTag ?? string.Empty,
                Position = request.Position
            };
            uint operationId = request.OperationId;
            uint expectedRevision = request.ExpectedRevision;
            string expectedToken = request.ExpectedToken ?? string.Empty;
            bool toChest = request.ToChest;
            int count = request.Count;
            string itemJson = request.ItemJson ?? string.Empty;

            WorldGameObject chest = null;
            NativeWgoIdResolver.Binding nativeBinding = default;
            bool validNetworkIdentity = identity.UniqueId > 0L &&
                !string.IsNullOrEmpty(identity.ObjId);
            bool exactNativeTarget = validNetworkIdentity &&
                NativeWgoIdResolver.TryResolveExact(
                    identity.UniqueId,
                    identity.ObjId,
                    identity.CustomTag,
                    out chest,
                    out nativeBinding);
            if (!IsOperationV3LeasePassiveCurrent(lease))
                return;
            ChestResultTargetPin chestTargetPin = retainedTargetPin;
            bool retainedTargetCurrent = retainedTargetPin == null ||
                ReferenceEquals(retainedTargetPin.Target, chest) &&
                IsChestResultTargetPinCurrent(
                    retainedTargetPin, resultHasEntry: false);
            if (!exactNativeTarget || chest == null || !retainedTargetCurrent ||
                (chestTargetPin == null &&
                 !TryCaptureChestResultTargetPin(
                     chest, accepted: false, resultHasEntry: false,
                     retainedNativeBinding: nativeBinding,
                     out chestTargetPin)))
            {
                chestRevisions.TryGetValue(
                    identity.UniqueId, out uint refusalRevision);
                bool refusalDispatched = BroadcastChestMoveResult(
                    senderID, operationId, false, refusalRevision,
                    "container identity could not be verified", null,
                    lease, () => IsOperationV3LeasePassiveCurrent(lease));
                NoteChestRejectVerdict(senderID, false, operationId, lease);
                if (!refusalDispatched && IsOperationV3LeasePassiveCurrent(lease))
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Chest operation {operationId} from " +
                        $"{senderID.m_SteamID} was refused before mutation because " +
                        "its exact native target could not be retained");
                return;
            }
            if (!IsOperationV3LeasePassiveCurrent(lease) ||
                !IsChestResultTargetPinCurrent(
                    chestTargetPin, resultHasEntry: false))
                return;
            Item chestData = chest?.data;
            List<Item> chestInventory = chestData?.inventory;
            List<Item> chestSecondary = chestData?.secondary_inventory;
            bool RequestChestTargetCurrent(
                OperationV3Lease targetLease,
                InventoryWgoEntry targetIdentity,
                WorldGameObject target,
                Item data,
                List<Item> inventory,
                List<Item> secondary) =>
                this.IsOperationV3ChestTargetCurrent(
                    targetLease, targetIdentity, target, data,
                    inventory, secondary, chestTargetPin);
            bool RequestChestTargetReferencesCurrent(
                OperationV3Lease targetLease,
                WorldGameObject target,
                Item data,
                List<Item> inventory,
                List<Item> secondary) =>
                this.IsOperationV3ChestTargetReferencesCurrent(
                    targetLease, target, data, inventory, secondary,
                    chestTargetPin);
            bool NestedCampaignCurrent()
            {
                if (nestedWitness == null || !lease.TypedCampaignSession)
                    return true;
                CampaignOperationBinding binding = lease.CampaignBinding;
                if (binding == null || !binding.IsPassiveCurrent())
                    return false;
                CampaignRevisionReference currentHead = binding.ReadCurrentHead();
                return currentHead != null && currentHead == binding.AdmittedHead &&
                    binding.IsPassiveCurrent() &&
                    IsOperationV3LeasePassiveCurrent(lease);
            }
            bool PinnedChestCurrent() =>
                RequestChestTargetReferencesCurrent(
                    lease, chest, chestData, chestInventory, chestSecondary);
            if (chest != null &&
                !RequestChestTargetCurrent(
                    lease, identity, chest, chestData,
                    chestInventory, chestSecondary))
                return;

            // Phase A SAVECUT: admitted, nothing decided or recorded yet. A deposit, or a starter claim (which
            // grants items), waits while the item hold is on or an earlier held frame waits. A withdrawal is a
            // report and is never held. A frame whose key was already decided falls through to the duplicate
            // answer below, as today.
            bool starterSource = !toChest && chest != null &&
                QuestSideEffectSync.IsUnclaimedPersonalRewardSource(chest);
            string operationKey = senderID.m_SteamID + ":" + operationId;
            if (!replayingHeldChestMove && (toChest || starterSource) &&
                ChestMovesWaitNow &&
                !processedChestOperations.Contains(operationKey) &&
                !uncertainChestOperations.Contains(operationKey))
            {
                HoldChestMove(
                    lease, senderID, request, chest, starterSource, nestedWitness,
                    chestTargetPin,
                    () => RequestChestTargetReferencesCurrent(
                        lease, chest, chestData, chestInventory,
                        chestSecondary));
                return;
            }
            if (processedChestOperations.Count >= 8192)
            {
                processedChestOperations.Clear();
                foreach (string uncertainOperation in uncertainChestOperations)
                    processedChestOperations.Add(uncertainOperation);
            }
            bool duplicate = processedChestOperations.Contains(operationKey);
            bool quarantineCapacityExhausted =
                !duplicate && uncertainChestOperations.Count >= 8192;
            if (!duplicate && !quarantineCapacityExhausted)
                processedChestOperations.Add(operationKey);
            long uniqueId = chest?.unique_id ?? identity.UniqueId;
            chestRevisions.TryGetValue(uniqueId, out uint currentRevision);
            bool accepted = false;
            string reason = string.Empty;
            NestedChestCustodyPlan nestedDepositPlan = null;
            Dictionary<string, int> nestedWithdrawalDocuments = null;
            Dictionary<string, int> nestedWithdrawalShells = null;
            Dictionary<string, string> nestedWithdrawalDocumentShellKeys = null;
            Item nestedWithdrawalRoot = null;

            if (duplicate)
            {
                if (uncertainChestOperations.Contains(operationKey))
                    return;
                reason = "duplicate operation";
            }
            else if (quarantineCapacityExhausted)
            {
                reason = "host operation quarantine capacity exhausted";
            }
            else if (chestData == null || !ShouldSyncWgo(chest))
            {
                if (!IsOperationV3LeasePassiveCurrent(lease))
                    return;
                reason = "container not found";
            }
            else
            {
                bool unclaimedStarter =
                    QuestSideEffectSync.IsUnclaimedPersonalRewardSource(chest);
                if (!RequestChestTargetCurrent(
                        lease, identity, chest, chestData,
                        chestInventory, chestSecondary))
                    return;

                if (!unclaimedStarter)
                {
                    bool prepared =
                        QuestSideEffectSync.TryPreparePersonalRewardContainerForMove(
                            chest,
                            out string preparationReason);
                    if (!RequestChestTargetCurrent(
                            lease, identity, chest, chestData,
                            chestInventory, chestSecondary))
                        return;
                    if (!prepared)
                    {
                        chestRevisions.TryGetValue(uniqueId, out currentRevision);
                        reason = preparationReason;
                    }
                }

                if (!string.IsNullOrEmpty(reason))
                {
                    // Starter preparation may reject after an authorized
                    // conversion; retain its deterministic result below.
                }
                else if (count <= 0 || count > 100000)
                {
                    reason = "invalid item count";
                }
                else if (toChest && nestedWitness == null &&
                         IsCampaignChestItemTreeDocument(itemJson))
                {
                    // A nested item document is not an ownership proof. The
                    // legacy subtype remains valid for flat items and every
                    // withdrawal, while nested deposits must name an exact
                    // acknowledged path or withdrawal receipt in subtype 12.
                    reason = "nested deposits require a witnessed personal source";
                }
                else if (nestedWitness != null &&
                         (!lease.TypedCampaignSession || !NestedCampaignCurrent()))
                {
                    reason = "nested deposit requires the current admitted campaign head";
                }
                else if (!IsOperationV3LeaseCurrent(lease) ||
                         !RequestChestTargetCurrent(
                             lease, identity, chest, chestData,
                             chestInventory, chestSecondary))
                {
                    return;
                }
                else if (HasUnsupportedNestedSecondaryForCampaignWgo(
                             chest, () => RequestChestTargetCurrent(
                                 lease, identity, chest, chestData,
                                 chestInventory, chestSecondary)))
                {
                    // P1-02: this copy of the chest holds an item whose own
                    // secondary list the native item JSON cannot carry (a
                    // change made here after the requester built its token), so
                    // neither the token nor an entry can be built. Answer with a
                    // refusal and no entry; otherwise the requester's move stays
                    // pending and holds every save. Nothing is moved.
                    reason = WithheldContainerReason;
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] Refused chest operation " + operationId +
                        " from " + senderID.m_SteamID + " on container uid=" + uniqueId +
                        ": " + WithheldContainerReason);
                }
                else if (expectedRevision != currentRevision ||
                         !string.Equals(
                             expectedToken,
                             BuildChestRevisionToken(
                                 chest,
                                 () => RequestChestTargetCurrent(
                                     lease, identity, chest, chestData,
                                     chestInventory, chestSecondary)),
                             StringComparison.Ordinal))
                {
                    if (!RequestChestTargetCurrent(
                            lease, identity, chest, chestData,
                            chestInventory, chestSecondary))
                        return;
                    if (!toChest &&
                        IsCampaignChestItemTreeDocument(itemJson) &&
                        TryCaptureNestedWithdrawalRefusalAnchor(
                            itemJson, count, chest, chestData, chestInventory,
                            chestSecondary, lease, identity, chestTargetPin,
                            out Item attemptedRoot,
                            out Dictionary<string, int> attemptedDocuments,
                            out Dictionary<string, int> attemptedShells,
                            out Dictionary<string, string> attemptedDocumentShellKeys) &&
                        RequestChestTargetCurrent(
                            lease, identity, chest, chestData,
                            chestInventory, chestSecondary))
                    {
                        nestedWithdrawalRoot = attemptedRoot;
                        nestedWithdrawalDocuments = attemptedDocuments;
                        nestedWithdrawalShells = attemptedShells;
                        nestedWithdrawalDocumentShellKeys =
                            attemptedDocumentShellKeys;
                    }
                    reason = "container changed before the operation reached the host";
                }
                else if (!(IsCampaignChestItemTreeDocument(itemJson)
                    ? TryDeserializeNestedChestMoveItem(
                        itemJson, chest,
                        () => RequestChestTargetCurrent(
                            lease, identity, chest, chestData,
                            chestInventory, chestSecondary),
                        out Item item, out string itemError)
                    : BoundedItemJson.TryDeserializeGuarded(
                        itemJson,
                        emptyCreatesDefaultItem: false,
                        ItemOwnershipContext.CampaignWorldState,
                        () => IsOperationV3LeasePassiveCurrent(lease),
                        out item, out itemError)))
                {
                    if (!IsOperationV3LeasePassiveCurrent(lease))
                        return;
                    reason = string.IsNullOrEmpty(itemError)
                        ? "invalid item"
                        : "invalid item";
                }
                else if (item == null || item.IsEmpty() ||
                         string.IsNullOrEmpty(item.id))
                {
                    reason = "invalid item";
                }
                else if (IsCampaignChestItemTreeDocument(itemJson) &&
                         item.value != count)
                {
                    reason = "nested item trees must move as a whole item";
                }
                else if (!RequestChestTargetCurrent(
                             lease, identity, chest, chestData,
                             chestInventory, chestSecondary))
                {
                    return;
                }
                else
                {
                    item.value = count;
                    item.equipped_as = ItemDefinition.EquipmentType.None;
                    bool nestedTree = IsCampaignChestItemTreeDocument(itemJson);
                    if (toChest && nestedTree)
                    {
                        if (nestedWitness == null)
                            reason = "nested deposits require a witnessed personal source";
                        else if (!NestedCampaignCurrent())
                            reason = "nested deposit requires the current admitted campaign head";
                        else if (!TryPrepareNestedChestCustodyPlan(
                                     lease, request, nestedWitness, chest,
                                     () => RequestChestTargetCurrent(
                                         lease, identity, chest, chestData,
                                         chestInventory, chestSecondary) &&
                                         NestedCampaignCurrent(),
                                     out nestedDepositPlan,
                                     out string nestedDepositRefusal))
                            reason = string.IsNullOrEmpty(nestedDepositRefusal)
                                ? "nested deposit source could not be proved"
                                : nestedDepositRefusal;
                    }
                    if (!string.IsNullOrEmpty(reason))
                    {
                        // The witness/path callback may have retired the
                        // operation; the final passive check below decides
                        // whether its refusal can still be published.
                    }
                    else if (unclaimedStarter)
                    {
                        // Each player takes the starter set for their own
                        // character in their own game (user decision 12-06),
                        // so a member's request to take or fill it moves
                        // nothing here.
                        reason = toChest
                            ? "collect the starter source before depositing items"
                            : "each player takes their starter set in their own game";
                    }
                    else
                    {
                        object applyScope = BeginRemoteApplyScope(lease);
                        if (applyScope == null)
                            return;
                        try
                        {
                            if (toChest)
                            {
                                int beforeCount = chestData.GetTotalCount(item.id, true);
                                if (!RequestChestTargetCurrent(
                                        lease, identity, chest, chestData,
                                        chestInventory, chestSecondary))
                                    return;
                                bool canAdd = nestedTree
                                    ? count == item.value &&
                                      TryChooseNestedChestItemDestination(
                                          chestData, item,
                                          () => RequestChestTargetCurrent(
                                              lease, identity, chest, chestData,
                                              chestInventory, chestSecondary),
                                          out Item _, out List<Item> _)
                                    : chestData.CanAddItem(item, true, true);
                                if (!RequestChestTargetCurrent(
                                        lease, identity, chest, chestData,
                                        chestInventory, chestSecondary))
                                    return;
                                if (canAdd)
                                {
                                    bool custodyReserved = false;
                                    if (nestedTree)
                                    {
                                        if (!NestedCampaignCurrent() ||
                                            !TryReserveNestedChestCustody(
                                                nestedDepositPlan, lease))
                                        {
                                            reason = "nested item custody changed before insertion";
                                            canAdd = false;
                                        }
                                        else
                                        {
                                            custodyReserved = true;
                                        }
                                    }
                                    if (!canAdd)
                                    {
                                        // The native chest is still untouched.
                                    }
                                    else
                                    {
                                    uncertainChestOperations.Add(operationKey);
                                    bool added = nestedTree
                                        ? TryAddNestedCampaignItem(
                                            chestData, item, count,
                                            () => RequestChestTargetCurrent(
                                                lease, identity, chest, chestData,
                                                chestInventory, chestSecondary))
                                        : chestData.AddItem(item, true);
                                    if (!RequestChestTargetCurrent(
                                            lease, identity, chest, chestData,
                                            chestInventory, chestSecondary))
                                        return;
                                    int afterCount = chestData.GetTotalCount(item.id, true);
                                    if (!RequestChestTargetCurrent(
                                            lease, identity, chest, chestData,
                                            chestInventory, chestSecondary))
                                        return;
                                    long actualDelta = (long)afterCount - beforeCount;
                                    if (actualDelta == 0L && !added)
                                    {
                                        if (custodyReserved)
                                            ReleaseNestedChestCustodyReservation(
                                                nestedDepositPlan);
                                        uncertainChestOperations.Remove(operationKey);
                                    }
                                    else if (actualDelta == count && added)
                                    {
                                        if (custodyReserved &&
                                            (!NestedCampaignCurrent() ||
                                             !CommitNestedChestCustodyReservation(
                                                 nestedDepositPlan, lease)))
                                        {
                                            CoopMod.Logger.LogError(
                                                "[InventorySync] Nested chest insertion succeeded " +
                                                "but its reserved personal custody could not be " +
                                                "settled; operation remains quarantined");
                                            return;
                                        }
                                        accepted = true;
                                    }
                                    else
                                    {
                                        CoopMod.Logger.LogError(
                                            "[InventorySync] Chest deposit returned an " +
                                            "unverifiable native result/delta; operation " +
                                            "remains quarantined without a terminal result");
                                        return;
                                    }
                                    }
                                }
                                if (!accepted && string.IsNullOrEmpty(reason))
                                    reason = canAdd
                                        ? "container did not accept the requested item count"
                                        : "container has no room";
                            }
                            else
                            {
                                int available = chestData.GetTotalCount(item.id, true);
                                if (!RequestChestTargetCurrent(
                                        lease, identity, chest, chestData,
                                        chestInventory, chestSecondary))
                                    return;
                                // A non-stackable withdrawal removes exactly the
                                // chest instance whose native document is the
                                // request's, never "the last slot with that
                                // id" (InventorySync.OperationV3ChestFence.cs).
                                // A typed campaign that cannot name that
                                // instance is answered with a refusal; a
                                // session with no typed campaign keeps the
                                // by-id removal when nothing matches. The
                                // candidate serialization is callback-capable,
                                // so the chest is pinned again after it.
                                bool withdrawalRefused = false;
                                Item removalInstance = null;
                                Item removalBag = null;
                                List<Item> removalItems = null;
                                int removalIndex = -1;
                                if (available >= count)
                                {
                                    bool instanceNamed = TrySelectChestWithdrawalInstance(
                                        lease.TypedCampaignSession, item, count, itemJson,
                                        chestInventory,
                                        () => RequestChestTargetCurrent(
                                            lease, identity, chest, chestData,
                                            chestInventory, chestSecondary),
                                        out removalInstance, out removalBag,
                                        out removalItems, out removalIndex,
                                        out string instanceReason);
                                    if (!RequestChestTargetCurrent(
                                            lease, identity, chest, chestData,
                                            chestInventory, chestSecondary))
                                        return;
                                    if (!instanceNamed)
                                    {
                                        withdrawalRefused = true;
                                        reason = instanceReason;
                                    }
                                    else if (IsCampaignChestItemTreeDocument(itemJson))
                                    {
                                        if (removalInstance == null ||
                                            !TryCollectNestedCustodyDocuments(
                                                removalInstance,
                                                () => RequestChestTargetCurrent(
                                                    lease, identity, chest, chestData,
                                                    chestInventory, chestSecondary),
                                                out nestedWithdrawalDocuments) ||
                                            !TryCollectNestedChestShells(
                                                removalInstance,
                                                () => RequestChestTargetCurrent(
                                                    lease, identity, chest, chestData,
                                                    chestInventory, chestSecondary),
                                                out nestedWithdrawalShells,
                                                out nestedWithdrawalDocumentShellKeys) ||
                                            !RequestChestTargetCurrent(
                                                lease, identity, chest, chestData,
                                                chestInventory, chestSecondary) ||
                                            !CanCommitAcceptedNestedChestWithdrawalReceipt(
                                                lease, operationId,
                                                nestedWithdrawalDocuments,
                                                nestedWithdrawalShells,
                                                nestedWithdrawalDocumentShellKeys))
                                        {
                                            nestedWithdrawalDocuments = null;
                                            nestedWithdrawalShells = null;
                                            nestedWithdrawalDocumentShellKeys = null;
                                            withdrawalRefused = true;
                                            reason = "nested withdrawal custody is unavailable";
                                        }
                                        else
                                        {
                                            nestedWithdrawalRoot = removalInstance;
                                        }
                                    }
                                }
                                // The reads above can run callbacks: the chosen
                                // instance must still sit in the container it
                                // was found in, or native would fall back to
                                // the last slot with that id.
                                if (available >= count && !withdrawalRefused &&
                                    removalInstance != null &&
                                    !IsChestWithdrawalInstanceHeld(
                                        chestInventory, removalInstance, removalBag,
                                        removalItems, removalIndex))
                                {
                                    withdrawalRefused = true;
                                    reason = ChestWithdrawalUnavailableReason;
                                }
                                if (available >= count && !withdrawalRefused)
                                {
                                    uncertainChestOperations.Add(operationKey);
                                    if (IsCampaignChestItemTreeDocument(itemJson))
                                    {
                                        bool removedExact = TryRemoveExactCampaignChestWithdrawal(
                                            chestInventory, removalInstance, removalBag,
                                            removalItems, removalIndex, itemJson,
                                            () => RequestChestTargetReferencesCurrent(
                                                lease, chest, chestData,
                                                chestInventory, chestSecondary));
                                        if (!removedExact)
                                        {
                                            uncertainChestOperations.Remove(operationKey);
                                            withdrawalRefused = true;
                                            reason = ChestWithdrawalUnavailableReason;
                                        }
                                        else if (!RequestChestTargetReferencesCurrent(
                                                     lease, chest, chestData,
                                                     chestInventory, chestSecondary))
                                        {
                                            // RemoveAt itself runs no game callback.
                                            // If the lease was retired by an
                                            // external lifecycle change, do not
                                            // publish a verdict for its successor.
                                            return;
                                        }
                                        else
                                        {
                                            if (nestedWithdrawalRoot == null ||
                                                !ReferenceEquals(
                                                    nestedWithdrawalRoot,
                                                    removalInstance) ||
                                                nestedWithdrawalDocuments == null ||
                                                nestedWithdrawalShells == null ||
                                                nestedWithdrawalDocumentShellKeys == null)
                                            {
                                                // This branch removed the exact
                                                // chest item. Without its matching
                                                // receipt, keep the operation
                                                // quarantined and send no verdict.
                                                return;
                                            }
                                            CommitAcceptedNestedChestWithdrawalReceipt(
                                                lease, operationId, removalInstance,
                                                itemJson, nestedWithdrawalDocuments,
                                                nestedWithdrawalShells,
                                                nestedWithdrawalDocumentShellKeys);
                                            accepted = true;
                                        }
                                    }
                                    else
                                    {
                                        if (!RequestChestTargetCurrent(
                                                lease, identity, chest, chestData,
                                                chestInventory, chestSecondary))
                                            return;
                                        bool removed = chestData.RemoveItem(
                                            removalInstance ?? item, count, removalBag);
                                        if (!RequestChestTargetCurrent(
                                                lease, identity, chest, chestData,
                                                chestInventory, chestSecondary))
                                            return;
                                        int afterCount = chestData.GetTotalCount(item.id, true);
                                        if (!RequestChestTargetCurrent(
                                                lease, identity, chest, chestData,
                                                chestInventory, chestSecondary))
                                            return;
                                        long actualDelta = (long)available - afterCount;
                                        if (actualDelta == 0L && !removed)
                                        {
                                            uncertainChestOperations.Remove(operationKey);
                                        }
                                        else if (actualDelta == count && removed)
                                        {
                                            accepted = true;
                                        }
                                        else
                                        {
                                            CoopMod.Logger.LogError(
                                                "[InventorySync] Chest withdrawal returned an " +
                                                "unverifiable native result/delta; operation " +
                                                "remains quarantined without a terminal result");
                                            return;
                                        }
                                    }
                                }
                                if (!accepted && !withdrawalRefused)
                                    reason = available >= count
                                        ? "container did not remove the requested item count"
                                        : ChestWithdrawalUnavailableReason;
                            }
                        }
                        finally
                        {
                            EndRemoteApplyScope(applyScope);
                        }
                    }
                }
            }

            if (!IsOperationV3LeasePassiveCurrent(lease))
                return;
            if (!accepted && !toChest && nestedWithdrawalDocuments != null &&
                nestedWithdrawalShells != null &&
                nestedWithdrawalDocumentShellKeys != null &&
                nestedWithdrawalRoot != null &&
                RequestChestTargetCurrent(
                    lease, identity, chest, chestData,
                    chestInventory, chestSecondary) &&
                IsOperationV3LeasePassiveCurrent(lease))
            {
                // A valid exact nested withdrawal that the host refused anchors
                // its own complete tree documents. It cannot create custody,
                // and a later personal snapshot cannot replenish these keys.
                AnchorNestedChestCustodyDocuments(
                    lease.SenderContinuation, lease.Session,
                    senderID.m_SteamID, nestedWithdrawalDocuments,
                    nestedWithdrawalShells,
                    nestedWithdrawalDocumentShellKeys);
            }
            if (accepted)
            {
                // The open-window lookup can re-enter game code. Complete it
                // while the prior revision is still intact, then commit only
                // while the same native target proof remains current.
                QueueOpenChestRedraw(uniqueId, PinnedChestCurrent);
                if (!IsOperationV3LeasePassiveCurrent(lease) ||
                    !PinnedChestCurrent())
                    return;
                currentRevision = IncrementChestRevision(
                    uniqueId, PinnedChestCurrent);
                if (!IsOperationV3LeasePassiveCurrent(lease) ||
                    !PinnedChestCurrent())
                    return;
            }

            bool resultDispatched = BroadcastChestMoveResult(
                senderID,
                operationId,
                accepted,
                currentRevision,
                reason,
                chest,
                lease,
                PinnedChestCurrent,
                chestTargetPin);
            if (!accepted)
                NoteChestRejectVerdict(senderID, starterSource, operationId, lease);
            if (!IsOperationV3LeasePassiveCurrent(lease) ||
                !PinnedChestCurrent() ||
                (accepted && !resultDispatched))
                return;
            if (accepted)
                uncertainChestOperations.Remove(operationKey);

            CoopMod.Logger.LogInfo(
                $"[InventorySync] Chest operation {operationId} from {senderID.m_SteamID} " +
                $"{(accepted ? "accepted" : "rejected")} uid={uniqueId} revision={currentRevision} " +
                $"direction={(toChest ? "deposit" : "withdraw")} item_count={count}" +
                (string.IsNullOrEmpty(reason) ? string.Empty : " reason=" + reason));
        }

        private bool IsOperationV3ChestTargetCurrent(
            OperationV3Lease lease,
            InventoryWgoEntry identity,
            WorldGameObject target,
            Item data,
            List<Item> inventory,
            List<Item> secondary,
            ChestResultTargetPin targetPin)
        {
            if (!IsOperationV3ChestTargetReferencesCurrent(
                    lease, target, data, inventory, secondary, targetPin))
                return false;

            WorldGameObject resolved = ResolveWgo(
                identity,
                () => IsOperationV3LeasePassiveCurrent(lease));
            return ReferenceEquals(resolved, target) &&
                IsOperationV3ChestTargetReferencesCurrent(
                    lease, target, data, inventory, secondary, targetPin);
        }

        private bool IsOperationV3ChestTargetReferencesCurrent(
            OperationV3Lease lease,
            WorldGameObject target,
            Item data,
            List<Item> inventory,
            List<Item> secondary,
            ChestResultTargetPin targetPin)
        {
            return IsOperationV3LeasePassiveCurrent(lease) && target != null &&
                IsChestResultTargetPinCurrent(targetPin, resultHasEntry: false) &&
                ReferenceEquals(targetPin.Target, target) &&
                ReferenceEquals(target.data, data) && data != null &&
                ReferenceEquals(data.inventory, inventory) &&
                ReferenceEquals(data.secondary_inventory, secondary);
        }

        // Member side (Phase A WP-14): tells the host it applied a rejected move. Sent through the result's own lease
        // and transport, like the personal checkpoint ACK, and only while that lease is still current.
        private bool SendChestMoveResultAck(CSteamID host, uint operationId, OperationV3Lease lease)
        {
            if (lease == null || lease.LocalIsHost || lease.Sender != host ||
                !IsOperationV3LeasePassiveCurrent(lease) ||
                !ReferenceEquals(SteamP2PManager.Instance, lease.Transport))
                return false;

            if (!InventoryOperationV3Codec.TryEncode(
                    new InventoryOperationV3Codec.ChestMoveResultAck
                    {
                        OperationId = operationId
                    },
                    out byte[] payload))
                return false;

            if (!IsOperationV3LeasePassiveCurrent(lease) ||
                !ReferenceEquals(SteamP2PManager.Instance, lease.Transport))
                return false;
            return TryCaptureInventoryResponseDispatchProof(
                    payload, lease.Session, host.m_SteamID,
                    lease.SenderContinuation, null,
                    out Func<bool> dispatchCurrent) &&
                lease.Transport.TrySendInventorySyncToHostGuarded(
                    payload, lease.Session,
                    () => IsOperationV3LeasePassiveCurrent(lease),
                    dispatchCurrent);
        }

        // Host side (Phase A WP-14): clears the refusal the member acknowledged. The authenticated sender and the
        // lease's session are checked in ClearChestRejectOnAck; a frame that does not match changes nothing.
        private void HandleChestMoveResultAck(
            CSteamID senderID,
            InventoryOperationV3Codec.ChestMoveResultAck ack,
            OperationV3Lease lease)
        {
            if (ack == null || lease == null || !lease.LocalIsHost ||
                lease.Sender != senderID || lease.Subtype != ChestMoveResultAck ||
                !IsOperationV3LeaseCurrent(lease))
                return;
            ClearChestRejectOnAck(senderID, ack.OperationId, lease);
        }

        private void HandleChestMoveResult(
            CSteamID senderID,
            InventoryOperationV3Codec.ChestMoveResult result,
            OperationV3Lease lease)
        {
            if (lease == null || lease.LocalIsHost ||
                lease.Sender != senderID || lease.Subtype != ChestMoveResult ||
                !IsOperationV3LeaseCurrent(lease))
                return;

            ulong targetSteamId = result.TargetSteamId;
            uint operationId = result.OperationId;
            bool accepted = result.Accepted;
            uint revision = result.Revision;
            string reason = result.Reason ?? string.Empty;

            // A receiving client is not the producer: it applies the host-authored
            // shared chest update under its own authenticated membership. The sender
            // was bound to the accepted session's host when this lease was
            // captured, so this is a value recheck, not a fresh Steam query. A
            // result for another actor still updates the shared chest; its
            // personal-state effects belong to that actor and are not applied here.
            ChestResultApplyVerdict applyVerdict = ChestResultApplyAdmission.Decide(
                IsOperationV3LeasePassiveCurrent(lease),
                lease.Sender == senderID &&
                    lease.Sender.m_SteamID != 0UL &&
                    lease.Session != null &&
                    lease.Sender.m_SteamID == lease.Session.HostSteamId,
                targetSteamId,
                lease.Session != null ? lease.Session.LocalActorSteamId : 0UL,
                out ChestResultApplyFailure applyFailure);
            if (applyVerdict == ChestResultApplyVerdict.Refuse)
            {
                // Each refusal reason means this frame is not authenticated as
                // the host's answer to a pending move of this client. A stale
                // attempt is no longer the session that produced the move; a
                // sender that is not that session's host may be forging a
                // verdict (a false rejection would duplicate a deposit, a false
                // acceptance would keep a withdrawal the host never made); and
                // without a local actor there is nobody whose move it could be.
                // So nothing is settled and a matching pending move is left
                // exactly as it is: it keeps waiting for the genuine verdict, and
                // the bounded wait in TryFindChestMoveHoldingBack and the reset
                // policy deal with it if none arrives.
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Refused a chest move result: " +
                    ChestResultApplyAdmission.Describe(applyFailure) +
                    "; operation " + operationId +
                    (pendingChestMoves.ContainsKey(operationId)
                        ? " stays pending and nothing is settled"
                        : " matches no pending move"));
                return;
            }

            InventoryWgoEntry entry = null;
            if (result.HasEntry && !result.EntryIsLocalPlayerInventory)
            {
                entry = new InventoryWgoEntry
                {
                    UniqueId = result.EntryUniqueId,
                    ObjId = result.EntryObjId ?? string.Empty,
                    CustomTag = result.EntryCustomTag ?? string.Empty,
                    IsLocalPlayerInventory = false,
                    Position = result.EntryPosition,
                    ItemJson = result.EntryItemJson ?? string.Empty,
                    SecondaryItemJsons = result.EntrySecondaryItemJsons ??
                        new List<string>()
                };
                entry.Key = BuildWgoKey(
                    false,
                    entry.UniqueId,
                    entry.ObjId,
                    entry.CustomTag,
                    ToUnityVector3(entry.Position));
            }

            bool targetsLocalActor =
                applyVerdict == ChestResultApplyVerdict.ApplySharedAndPersonal;

            // The table entry for this operation id is what must stay unchanged
            // while the result is handled; only an entry registered by this
            // lease's own session and reset incarnation is the host's answer
            // to settle. Any other entry (an earlier session's, whose ids
            // restart) is left alone and nothing is settled.
            ChestMoveCapture tableEntry = null;
            if (targetsLocalActor)
                pendingChestMoves.TryGetValue(operationId, out tableEntry);
            ChestMoveCapture pending =
                tableEntry != null && IsPendingChestMoveAnsweredBy(tableEntry, lease)
                    ? tableEntry
                    : null;
            if (tableEntry != null && pending == null)
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Chest operation {operationId} has a pending " +
                    "move from another session or reset incarnation; the host's " +
                    "answer does not settle it");
            bool PendingStateCurrent()
            {
                if (!targetsLocalActor)
                    return true;
                bool found = pendingChestMoves.TryGetValue(
                    operationId, out ChestMoveCapture currentPending);
                return tableEntry == null
                    ? !found
                    : found && ReferenceEquals(currentPending, tableEntry);
            }
            bool ResultCurrent() => IsOperationV3LeasePassiveCurrent(lease) &&
                PendingStateCurrent();
            if (!ResultCurrent())
                return;

            if (pending != null)
            {
                // The first authenticated verdict stands. It is on record before
                // any settlement step can fail, so a reset never reverses a delta
                // the host accepted nor keeps one it rejected, and a later
                // contradicting frame (for example a duplicate-operation
                // rejection after an acceptance) cannot undo it.
                if (pending.VerdictReceived && pending.VerdictAccepted != accepted)
                {
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Ignored a contradicting host verdict for " +
                        $"chest operation {operationId}; the first verdict stands");
                    return;
                }
                pending.VerdictReceived = true;
                pending.VerdictAccepted = accepted;
                if (!TryResolveChestMovePlayer(
                        pending, lease, out Item _, out GameSave _))
                {
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] The host " +
                        (accepted ? "accepted" : "rejected") +
                        $" chest operation {operationId} but its actor or " +
                        "personal inventory is no longer the captured one; the " +
                        "verdict is recorded and not applied here");
                    return;
                }
            }

            bool rollbackSucceeded = true;
            if (targetsLocalActor && pending != null && !accepted &&
                !pending.ResultRollbackApplied)
            {
                if (IsVacuousPendingChestMove(pending))
                {
                    // A starter-container claim never moved anything natively on
                    // this client, so there is no optimistic delta to reverse.
                    pending.ResultRollbackApplied = true;
                }
                else
                {
                    if (!TryReservePersonalChestRollback(pending))
                    {
                        CoopMod.Logger.LogError(
                            $"[InventorySync] The host rejected chest operation " +
                            $"{operationId}, but an earlier reversal of its " +
                            "personal delta was started and did not finish; it is " +
                            "not replayed");
                        return;
                    }
                    if (!PendingStateCurrent())
                        return;
                    rollbackSucceeded = RestorePersonalInventoryDelta(
                        pending,
                        lease,
                        ResultCurrent);
                    if (!rollbackSucceeded || !ResultCurrent())
                    {
                        if (!rollbackSucceeded)
                            CoopMod.Logger.LogError(
                                $"[InventorySync] The host rejected chest " +
                                $"operation {operationId}, but its optimistic " +
                                "personal delta could not be reversed safely; the " +
                                "move stays pending and the reversal is not " +
                                "replayed");
                        return;
                    }
                    pending.ResultRollbackApplied = true;
                }
            }

            // The optimistic delta of a rejected move is back in this member's inventory. Only now may the host's
            // refusal of its next save ask be lifted, so the acknowledgement is sent here, after the rollback.
            if (targetsLocalActor && pending != null && !accepted && pending.ResultRollbackApplied)
                SendChestMoveResultAck(senderID, operationId, lease);

            bool entryIsStale = false;
            if (entry != null)
            {
                if (!ResultCurrent()) return;
                chestRevisions.TryGetValue(entry.UniqueId, out uint currentRevision);
                entryIsStale = revision < currentRevision;
            }
            if (entry != null && !entryIsStale)
            {
                if (!ResultCurrent()) return;
                WorldGameObject entryTarget = null;
                NativeWgoIdResolver.Binding entryTargetBinding = default;
                bool entryTargetBound = entry.UniqueId > 0L &&
                    !string.IsNullOrEmpty(entry.ObjId) &&
                    NativeWgoIdResolver.TryResolveExact(
                        entry.UniqueId,
                        entry.ObjId,
                        entry.CustomTag ?? string.Empty,
                        out entryTarget,
                        out entryTargetBinding);
                bool EntryTargetCurrent() => entryTargetBound &&
                    ReferenceEquals(entryTargetBinding.Target, entryTarget) &&
                    NativeWgoIdResolver.IsCurrentTarget(
                        entryTargetBinding, entryTarget) &&
                    ResultCurrent();
                if (!ResultCurrent()) return;

                // A typed campaign session proves its authenticated head,
                // enrollment and any claimed worker custody before the first
                // callback-capable read of the host's entry, and again immediately
                // before the mutation sink. It also seals the finished native
                // candidate to its content, its chest and the admitted head, and
                // compares that seal in the same pre-sink window and once more as
                // the last check (ChestResultCandidate). A refusal at any of these
                // points has mutated nothing: the shared entry is withheld, its
                // revision and baseline are not advanced, and the actor's own
                // settlement below still runs, so no item is lost or duplicated
                // and the next host-published state of this chest (or the
                // stale-revision refusal that carries it) resynchronizes only this
                // chest. A session with no typed campaign keeps the context-only
                // checks and seals nothing.
                //
                // The fence hands back two passive predicates. bindingCurrent
                // is the attempt itself (lease and enrollment) and is this
                // handler's continuation: false means the attempt is over and
                // nothing is settled. custodyCurrent adds everything about the
                // worker registry (the captured registry object and the
                // retained evidence) and goes only to the fence and the sealed
                // candidate, whose refusals are reported below. So a changed
                // worker record and a replaced registry object both withhold
                // the entry and still settle the actor's move instead of
                // ending the handler.
                ChestResultApplyFence fence = null;
                Func<bool> bindingCurrent = null;
                Func<bool> custodyCurrent = null;
                string fenceRefusal = string.Empty;
                ItemDocumentFingerprint expectedDocument = null;
                bool documentHeld = true;
                if (lease.TypedCampaignSession &&
                    !ItemDocumentFingerprint.TryCreate(entry.ItemJson,
                        entry.SecondaryItemJsons, out expectedDocument,
                        out string documentError))
                {
                    documentHeld = false;
                    fenceRefusal = "the received chest document could not be " +
                        "fingerprinted: " + (string.IsNullOrEmpty(documentError)
                            ? "no reason given" : documentError);
                }
                bool fenceHeld = entryTargetBound && EntryTargetCurrent() &&
                    (!lease.TypedCampaignSession ||
                     (documentHeld && TryCreateChestResultFence(
                         lease, entry, out fence, out bindingCurrent,
                         out custodyCurrent, out fenceRefusal)));
                if (!entryTargetBound || !EntryTargetCurrent())
                    fenceRefusal = "the exact native chest target could not be retained";
                // WP-8 (decision 28): the head this client captured when the move began must still be admitted. A
                // change withholds the shared entry, as a fence refusal does; the actor's settlement below still runs.
                if (fenceHeld && pending != null && !IsChestBeginHeadStillAdmittedAtResult(pending, lease))
                {
                    fenceHeld = false;
                    fenceRefusal = "the campaign head changed since this client began the chest move";
                }
                if (!ResultCurrent())
                    return;
                bool refusedBeforeMutation = !fenceHeld;
                if (fenceHeld)
                {
                    object applyScope = BeginRemoteApplyScope(lease);
                    if (applyScope == null)
                        return;
                    bool applied;
                    try
                    {
                        Func<bool> sharedCurrent = bindingCurrent == null
                            ? (Func<bool>)(() => ResultCurrent() && EntryTargetCurrent())
                            : () => ResultCurrent() && EntryTargetCurrent() &&
                                bindingCurrent();
                        ChestResultCandidate candidate = null;
                        string candidateRefusal = string.Empty;
                        Func<Item, WorldGameObject, Func<bool>> sealCandidate = fence == null
                            ? null
                            : (Func<Item, WorldGameObject, Func<bool>>)((prepared, chest) =>
                            {
                                if (!TryPrepareChestResultCandidate(
                                        lease, custodyCurrent, prepared, chest,
                                        entry.ItemJson, entry.SecondaryItemJsons,
                                        expectedDocument, operationId,
                                        out candidate, out candidateRefusal))
                                    return null;
                                // The fence resolved the claim derived from the
                                // received documents; the tree about to be
                                // installed must carry exactly the same worker
                                // identities. A mismatch is a refusal before the
                                // sink, not a settlement or a revision change.
                                if (!fence.ClaimsMatch(candidate.NativeProducerClaim))
                                {
                                    candidate = null;
                                    candidateRefusal =
                                        "the sealed chest candidate's native worker claim " +
                                        "does not match the received documents";
                                    return null;
                                }
                                return () =>
                                {
                                    if (!candidate.MatchesOperation(operationId))
                                    {
                                        candidateRefusal =
                                            "the chest candidate is not bound to the current operation";
                                        return false;
                                    }
                                    return candidate.IsContentCurrent(out candidateRefusal);
                                };
                            });
                        Func<bool> beforeMutation = fence == null
                            ? null
                            : (Func<bool>)(() =>
                            {
                                if (fence.IsCurrent(sharedCurrent) &&
                                    IsChestResultCandidateCurrent(
                                        entry, candidate, sharedCurrent,
                                        out candidateRefusal))
                                    return true;
                                refusedBeforeMutation = true;
                                return false;
                            });
                        applied = ApplyChestWgoEntry(
                            entry, lease, sharedCurrent, beforeMutation,
                            () => refusedBeforeMutation = true, sealCandidate);
                        if (!ResultCurrent())
                            return;
                        if (!EntryTargetCurrent())
                        {
                            refusedBeforeMutation = true;
                            if (string.IsNullOrEmpty(candidateRefusal))
                                fenceRefusal = "the exact native chest target changed during installation";
                        }
                        if (!applied && !refusedBeforeMutation)
                            return;
                        if (applied)
                        {
                            QueueOpenChestRedraw(
                                entry.UniqueId,
                                () => ResultCurrent() && EntryTargetCurrent());
                            if (!ResultCurrent())
                                return;
                            if (!EntryTargetCurrent())
                            {
                                refusedBeforeMutation = true;
                                if (string.IsNullOrEmpty(candidateRefusal))
                                    fenceRefusal = "the exact native chest target changed before revision commit";
                            }
                            else
                            {
                                chestRevisions[entry.UniqueId] = revision;
                                hostBaselineWgoFingerprints[entry.Key] = entry.Fingerprint;
                            }
                        }
                        else
                        {
                            fenceRefusal = candidateRefusal.Length > 0
                                ? candidateRefusal
                                : "the admitted campaign binding or the chest target changed before the chest entry was applied";
                        }
                    }
                    finally
                    {
                        EndRemoteApplyScope(applyScope);
                    }
                }

                if (refusedBeforeMutation)
                {
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] Withheld the host's chest entry uid=" +
                        entry.UniqueId + " revision=" + revision + ": " +
                        fenceRefusal + "; the chest keeps its previous revision " +
                        "and resynchronizes from the next host-published state");
                }
            }

            if (!ResultCurrent())
                return;
            suppressSendUntil = Time.realtimeSinceStartup + EchoSuppressSeconds;
            if (!ResultCurrent())
                return;

            if (!targetsLocalActor)
                return;
            if (pending != null)
            {
                if (!PendingStateCurrent())
                    return;

                if (accepted && pending.NestedItemMove &&
                    !pending.RequestedToChest)
                    TryRecordLocalNestedWithdrawalReceipt(
                        pending, lease, ResultCurrent);
                else if (accepted && pending.NestedPersonalSourceKind ==
                             InventoryOperationV3Codec.NestedChestDepositWithdrawalReceiptSource)
                    RetireLocalNestedWithdrawalReceipt(
                        pending.NestedPersonalWithdrawalReceiptOperationId,
                        pending.Actor, lease.Session);
                if (!ResultCurrent())
                    return;
            }

            if (pending != null)
            {
                if (!ResultCurrent()) return;
                pendingChestMoves.Remove(operationId);
                if (!IsOperationV3LeasePassiveCurrent(lease))
                    return;
            }
            if (!accepted)
            {
                if (pending == null)
                {
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Rejected chest operation {operationId} " +
                        $"had no pending local move to roll back: {reason}");
                }
                else if (rollbackSucceeded)
                {
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Reversed the optimistic personal " +
                        $"inventory delta after rejected chest operation " +
                        $"{operationId}: {reason}");
                }
            }
            if (!IsOperationV3LeasePassiveCurrent(lease))
                return;
            MarkPersonalInventoryCheckpointDirty(lease);
            TrySendPersonalInventoryCheckpoint(lease);

            // Tell the player, last, after everything is settled: the notice
            // decides nothing. Only this actor's own pending move whose
            // rejection was just reversed is announced, with fixed local text
            // (never the host's reason) and the shared two-second limit. A
            // result for another actor, an accepted move and a rejection that
            // matches no pending move show nothing.
            if (!accepted && pending != null && rollbackSucceeded &&
                IsOperationV3LeasePassiveCurrent(lease))
                ReportChestMoveRefusedLocally(
                    ReferenceEquals(
                        pending.LocalAuthority?.LocalPlayer, lease.LocalPlayer)
                        ? pending.LocalAuthority
                        : null,
                    ChestMoveHostRejectionChatLine,
                    ChestMoveHostRejectionBubbleText);
        }

        private bool TryRecordLocalNestedWithdrawalReceipt(
            ChestMoveCapture pending,
            OperationV3Lease lease,
            Func<bool> isCurrent)
        {
            if (pending == null || lease == null || !pending.NestedItemMove ||
                pending.RequestedToChest || pending.Actor == null ||
                pending.LocalAuthority?.Session == null ||
                !ReferenceEquals(pending.LocalAuthority.Session, lease.Session) ||
                !SameCharacterContinuation(
                    pending.Actor, pending.LocalAuthority.LocalContinuation) ||
                !ReferenceEquals(
                    pending.PlayerData, pending.LocalAuthority.LocalPlayerData) ||
                pending.NestedMovePlan?.Item == null ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !IsLocalOperationAuthorityPassiveCurrent(pending.LocalAuthority) ||
                !ContainsItemReferenceGuarded(
                    pending.PlayerData, pending.NestedMovePlan.Item, 0, isCurrent) ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            if (localNestedWithdrawalReceipts.Count >= 4096 &&
                !localNestedWithdrawalReceipts.ContainsKey(pending.OperationId))
                return false;
            var receipt = new LocalNestedWithdrawalReceipt
            {
                OperationId = pending.OperationId,
                Actor = pending.Actor,
                Session = lease.Session,
                Root = pending.NestedMovePlan.Item,
                RootJson = pending.ItemJson ?? string.Empty
            };
            if (!TryCaptureLocalNestedWithdrawalReceiptOccurrenceSnapshot(
                    receipt, isCurrent,
                    out NestedPersonalCheckpointReferenceSnapshot receiptSnapshot) ||
                !ReferenceEquals(pending.NestedMovePlan.Item, receipt.Root) ||
                !ReferenceEquals(pending.PlayerData, pending.LocalAuthority.LocalPlayerData) ||
                !ReferenceEquals(pending.LocalAuthority.Session, lease.Session) ||
                !SameCharacterContinuation(
                    pending.Actor, pending.LocalAuthority.LocalContinuation) ||
                !TrySerializeNestedChestMoveItem(
                    receipt.Root, isCurrent, out string confirmedRootJson) ||
                !string.Equals(
                    confirmedRootJson, receipt.RootJson, StringComparison.Ordinal) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !IsLocalOperationAuthorityPassiveCurrent(pending.LocalAuthority) ||
                !ReferenceEquals(pending.NestedMovePlan.Item, receipt.Root) ||
                !ReferenceEquals(pending.PlayerData, pending.LocalAuthority.LocalPlayerData) ||
                !ReferenceEquals(pending.LocalAuthority.Session, lease.Session) ||
                !SameCharacterContinuation(
                    pending.Actor, pending.LocalAuthority.LocalContinuation) ||
                !ContainsItemReferenceGuarded(
                    pending.PlayerData, receipt.Root, 0, isCurrent) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !IsNestedPersonalReferenceSnapshotGraphCurrent(receiptSnapshot))
                return false;

            localNestedWithdrawalReceipts[pending.OperationId] = receipt;
            localNestedWithdrawalReceiptReferenceSnapshots.Remove(receipt);
            localNestedWithdrawalReceiptReferenceSnapshots.Add(
                receipt, receiptSnapshot);
            return true;
        }

        private void RetireLocalNestedWithdrawalReceipt(
            uint operationId,
            CharacterHandleContinuation actor,
            ActorOperationSessionBinding session)
        {
            if (operationId != 0U &&
                localNestedWithdrawalReceipts.TryGetValue(
                    operationId, out LocalNestedWithdrawalReceipt receipt) &&
                SameCharacterContinuation(receipt.Actor, actor) &&
                ReferenceEquals(receipt.Session, session))
                localNestedWithdrawalReceipts.Remove(operationId);
        }

        private bool TryCaptureNestedWithdrawalRefusalAnchor(
            string itemJson,
            int count,
            WorldGameObject chest,
            Item chestData,
            List<Item> chestInventory,
            List<Item> chestSecondary,
            OperationV3Lease lease,
            InventoryWgoEntry identity,
            ChestResultTargetPin targetPin,
            out Item exactRoot,
            out Dictionary<string, int> documents,
            out Dictionary<string, int> shells,
            out Dictionary<string, string> documentShellKeys)
        {
            exactRoot = null;
            documents = null;
            shells = null;
            documentShellKeys = null;
            if (lease == null || count <= 0 || count > 100000 ||
                !IsCampaignChestItemTreeDocument(itemJson))
                return false;
            bool IsCurrent() => IsOperationV3ChestTargetCurrent(
                lease, identity, chest, chestData, chestInventory,
                chestSecondary, targetPin);
            if (!TryDeserializeNestedChestMoveItem(
                    itemJson, chest, IsCurrent,
                    out Item decoded, out string _) ||
                decoded == null || decoded.IsEmpty() || decoded.value != count ||
                !IsCurrent())
                return false;
            if (!TrySelectChestWithdrawalInstance(
                    true, decoded, count, itemJson, chestInventory, IsCurrent,
                    out Item instance, out Item bag, out List<Item> sourceItems,
                    out int sourceIndex, out string _) ||
                instance == null ||
                !IsChestWithdrawalInstanceHeld(
                    chestInventory, instance, bag, sourceItems, sourceIndex) ||
                !TryCollectNestedCustodyDocuments(
                    instance, IsCurrent, out documents) ||
                !TryCollectNestedChestShells(
                    instance, IsCurrent, out shells, out documentShellKeys) ||
                !IsCurrent())
            {
                documents = null;
                shells = null;
                documentShellKeys = null;
                return false;
            }
            exactRoot = instance;
            return true;
        }

        private bool CanCommitAcceptedNestedChestWithdrawalReceipt(
            OperationV3Lease lease,
            uint operationId,
            Dictionary<string, int> documents,
            Dictionary<string, int> shells,
            Dictionary<string, string> documentShellKeys)
        {
            CharacterHandleContinuation actor = lease?.SenderContinuation;
            ActorOperationSessionBinding session = lease?.Session;
            if (actor == null || actor.SteamId == 0UL || session == null ||
                operationId == 0U || documents == null ||
                shells == null || documentShellKeys == null ||
                documents.Count == 0 ||
                documents.Count > MaxNestedChestCustodyDocuments ||
                shells.Count == 0 || shells.Count > MaxNestedChestCustodyDocuments ||
                documentShellKeys.Count != documents.Count)
                return false;
            nestedChestCustodyByActor.TryGetValue(
                actor.SteamId, out NestedChestCustodyState state);
            bool sameState = state != null &&
                ReferenceEquals(state.Session, session) &&
                SameCharacterContinuation(state.Actor, actor);
            int availableCount = sameState ? state.AvailableDocuments.Count : 0;
            int touchedCount = sameState ? state.TouchedDocuments.Count : 0;
            int availableShellCount = sameState ? state.AvailableShells.Count : 0;
            int touchedShellCount = sameState ? state.TouchedShells.Count : 0;
            int withdrawalCount = sameState ? state.Withdrawals.Count : 0;
            if (withdrawalCount >= MaxNestedChestWithdrawalReceipts ||
                (sameState && state.Withdrawals.ContainsKey(operationId)) ||
                (sameState && operationId <= state.LastWithdrawalOperationId) ||
                (long)availableCount + documents.Count > MaxNestedChestCustodyDocuments ||
                (long)touchedCount + documents.Count > MaxNestedChestCustodyDocuments ||
                (long)availableShellCount + shells.Count > MaxNestedChestCustodyDocuments ||
                (long)touchedShellCount + shells.Count > MaxNestedChestCustodyDocuments)
                return false;
            foreach (KeyValuePair<string, int> document in documents)
            {
                if (string.IsNullOrEmpty(document.Key) || document.Value <= 0)
                    return false;
                int old = sameState && state.AvailableDocuments.TryGetValue(
                    document.Key, out int existing) ? existing : 0;
                if ((long)old + document.Value > int.MaxValue)
                    return false;
            }
            foreach (KeyValuePair<string, int> shell in shells)
            {
                if (string.IsNullOrEmpty(shell.Key) || shell.Value <= 0)
                    return false;
                int old = sameState && state.AvailableShells.TryGetValue(
                    shell.Key, out int existing) ? existing : 0;
                if ((long)old + shell.Value > int.MaxValue)
                    return false;
            }
            foreach (KeyValuePair<string, string> entry in documentShellKeys)
                if (string.IsNullOrEmpty(entry.Key) ||
                    string.IsNullOrEmpty(entry.Value) ||
                    !documents.ContainsKey(entry.Key) ||
                    !shells.ContainsKey(entry.Value))
                    return false;
            return IsOperationV3LeasePassiveCurrent(lease);
        }

        private static bool TryCollectNestedChestShells(
            Item root,
            Func<bool> isCurrent,
            out Dictionary<string, int> shells,
            out Dictionary<string, string> documentShellKeys)
        {
            return TryCollectNestedChestShells(
                root == null ? null : new[] { root }, isCurrent,
                out shells, out documentShellKeys);
        }

        private static bool TryCollectNestedChestShells(
            RemotePersonalInventoryCheckpoint checkpoint,
            Func<bool> isCurrent,
            out Dictionary<string, int> shells,
            out Dictionary<string, string> documentShellKeys)
        {
            return TryCollectNestedChestShells(
                checkpoint, isCurrent, out shells, out documentShellKeys, out _);
        }

        private static bool TryCollectNestedChestShells(
            RemotePersonalInventoryCheckpoint checkpoint,
            Func<bool> isCurrent,
            out Dictionary<string, int> shells,
            out Dictionary<string, string> documentShellKeys,
            out HashSet<string> bagShellKeys)
        {
            shells = null;
            documentShellKeys = null;
            bagShellKeys = null;
            if (checkpoint?.Inventory == null || !IsCurrentOrUnscoped(isCurrent))
                return false;
            Item inventory = checkpoint.Inventory;
            List<Item> primary = inventory.inventory;
            List<Item> secondary = inventory.secondary_inventory;
            if ((primary?.Count ?? 0) > 1024 ||
                (secondary?.Count ?? 0) > 1024 ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;
            var roots = new List<Item>(
                (primary?.Count ?? 0) + (secondary?.Count ?? 0));
            if (primary != null)
                foreach (Item item in primary)
                    if (item != null) roots.Add(item);
            if (secondary != null)
                foreach (Item item in secondary)
                    if (item != null) roots.Add(item);
            return TryCollectNestedChestShells(
                roots, isCurrent, out shells, out documentShellKeys,
                out bagShellKeys);
        }

        private static bool TryCollectNestedChestShells(
            IEnumerable<Item> roots,
            Func<bool> isCurrent,
            out Dictionary<string, int> shells,
            out Dictionary<string, string> documentShellKeys)
        {
            return TryCollectNestedChestShells(
                roots, isCurrent, out shells, out documentShellKeys, out _);
        }

        private static bool TryCollectNestedChestShells(
            IEnumerable<Item> roots,
            Func<bool> isCurrent,
            out Dictionary<string, int> shells,
            out Dictionary<string, string> documentShellKeys,
            out HashSet<string> bagShellKeys)
        {
            shells = null;
            documentShellKeys = null;
            bagShellKeys = null;
            if (roots == null || !IsCurrentOrUnscoped(isCurrent))
                return false;

            var pending = new Stack<KeyValuePair<Item, int>>();
            var visited = new HashSet<Item>(
                CampaignChestItemReferenceComparer.Instance);
            foreach (Item root in roots)
                if (root != null)
                    pending.Push(new KeyValuePair<Item, int>(root, 0));
            var collectedShells = new Dictionary<string, int>(StringComparer.Ordinal);
            var collectedDocumentShellKeys =
                new Dictionary<string, string>(StringComparer.Ordinal);
            var collectedBagShellKeys = new HashSet<string>(StringComparer.Ordinal);
            int nodes = 0;
            int serializedSourceBytes = 0;
            while (pending.Count > 0)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
                KeyValuePair<Item, int> entry = pending.Pop();
                Item item = entry.Key;
                if (item == null || entry.Value < 0 ||
                    entry.Value > MaxPersonalItemPathDepth ||
                    ++nodes > MaxNestedChestCustodyDocuments ||
                    !visited.Add(item) ||
                    !TrySerializeNestedChestMoveItem(
                        item, isCurrent, out string document) ||
                    string.IsNullOrEmpty(document) ||
                    Encoding.UTF8.GetByteCount(document) >
                        MaxNestedChestCustodyShellSourceBytes - serializedSourceBytes ||
                    !TryCreateNestedChestShellDocument(
                        item, document, isCurrent, out string shell) ||
                    string.IsNullOrEmpty(shell) ||
                    !IsCurrentOrUnscoped(isCurrent))
                    return false;
                bool isBag = item.is_bag;
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
                serializedSourceBytes += Encoding.UTF8.GetByteCount(document);

                if (collectedShells.TryGetValue(shell, out int shellCount))
                {
                    if (shellCount == int.MaxValue) return false;
                    collectedShells[shell] = shellCount + 1;
                }
                else
                {
                    collectedShells.Add(shell, 1);
                }
                if (isBag)
                    collectedBagShellKeys.Add(shell);
                if (collectedDocumentShellKeys.TryGetValue(
                        document, out string previousShell))
                {
                    if (!string.Equals(
                            previousShell, shell, StringComparison.Ordinal))
                        return false;
                }
                else
                {
                    collectedDocumentShellKeys.Add(document, shell);
                }

                List<Item> primary = item.inventory;
                List<Item> secondary = item.secondary_inventory;
                if (!IsCurrentOrUnscoped(isCurrent) ||
                    (primary?.Count ?? 0) > 1024 ||
                    (secondary?.Count ?? 0) > 1024)
                    return false;
                if (secondary != null)
                    for (int index = secondary.Count - 1; index >= 0; index--)
                        if (secondary[index] != null)
                            pending.Push(new KeyValuePair<Item, int>(
                                secondary[index], entry.Value + 1));
                if (primary != null)
                    for (int index = primary.Count - 1; index >= 0; index--)
                        if (primary[index] != null)
                            pending.Push(new KeyValuePair<Item, int>(
                                primary[index], entry.Value + 1));
            }

            shells = collectedShells;
            documentShellKeys = collectedDocumentShellKeys;
            bagShellKeys = collectedBagShellKeys;
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool TryCreateNestedChestShellDocument(
            Item source,
            string sourceDocument,
            Func<bool> isCurrent,
            out string shellDocument)
        {
            shellDocument = string.Empty;
            if (source == null || string.IsNullOrEmpty(sourceDocument) ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;
            List<Item> sourcePrimary = source.inventory;
            List<Item> sourceSecondary = source.secondary_inventory;
            if ((sourcePrimary?.Count ?? 0) > 1024 ||
                (sourceSecondary?.Count ?? 0) > 1024 ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;
            if (!BoundedNestedSecondaryItemJson.TryDeserializeCampaignChestItemGuarded(
                    sourceDocument, emptyCreatesDefaultItem: false,
                    isCurrent, out Item shell,
                    out ItemProducerClaim _, out string _) ||
                shell == null || !IsCurrentOrUnscoped(isCurrent))
                return false;

            // Decode the exact admitted document into a detached Item, then
            // strip both child collections completely. The native codec retains
            // every intrinsic field (including parameters and worker ownership),
            // while this quantity key remains stable as children move, slot
            // counts change, or a native list changes between null and empty.
            // No live personal or chest tree is modified.
            shell.inventory = new List<Item>();
            shell.secondary_inventory = new List<Item>();

            if (!TrySerializeNestedChestMoveItem(
                    shell, isCurrent, out shellDocument) ||
                string.IsNullOrEmpty(shellDocument) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !TrySerializeNestedChestMoveItem(
                    source, isCurrent, out string sourceAfter) ||
                !string.Equals(
                    sourceDocument, sourceAfter, StringComparison.Ordinal) ||
                !IsCurrentOrUnscoped(isCurrent))
            {
                shellDocument = string.Empty;
                return false;
            }
            return true;
        }

        private static bool TryAttachNestedChestShellKeys(
            List<NestedChestCheckpointOccurrence> occurrences,
            Dictionary<string, string> documentShellKeys)
        {
            if (occurrences == null || documentShellKeys == null)
                return false;
            foreach (NestedChestCheckpointOccurrence occurrence in occurrences)
            {
                if (occurrence == null ||
                    !documentShellKeys.TryGetValue(
                        occurrence.ItemJson, out string shellKey) ||
                    string.IsNullOrEmpty(shellKey))
                    return false;
                occurrence.ShellKey = shellKey;
            }
            return true;
        }

        private NestedChestCustodyCheckpointPlan PrepareNestedChestCustodyCheckpoint(
            OperationV3Lease lease,
            ulong actorSteamId,
            PersonalCheckpointPin previousCheckpoint,
            RemotePersonalInventoryCheckpoint candidate)
        {
            if (lease == null || candidate == null || actorSteamId == 0UL)
                return null;

            nestedChestCustodyByActor.TryGetValue(
                actorSteamId, out NestedChestCustodyState existing);
            var plan = new NestedChestCustodyCheckpointPlan
            {
                ActorSteamId = actorSteamId,
                Session = lease.Session,
                Actor = candidate.Actor,
                PreviousCheckpoint = previousCheckpoint,
                Candidate = candidate,
                PreviousState = existing,
                PreviousGeneration = existing?.MutationGeneration ?? 0L,
                PreviousOverflowed = existing?.Overflowed ?? false,
                HadPreviousState = existing != null
            };
            if (!IsPersonalOperationLeasePassiveCurrent(
                    lease, lease.Sender, PersonalInventoryCheckpoint, localIsHost: true) ||
                !ReferenceEquals(candidate.Session, lease.Session) ||
                !IsNestedChestCustodyCheckpointPlanCurrent(plan, lease))
                return plan;

            bool sameState = existing != null &&
                ReferenceEquals(existing.Session, lease.Session) &&
                SameCharacterContinuation(existing.Actor, candidate.Actor);
            if (sameState && existing.Reservations.Count > 0)
            {
                // A clean checkpoint cannot be reconciled while a chest move
                // has reserved an exact source. Leave the checkpoint retryable
                // until that native insertion settles.
                plan.BlockedByReservation = true;
                return plan;
            }

            Dictionary<string, int> reportedDocuments;
            List<NestedChestCheckpointOccurrence> occurrences;
            Dictionary<string, int> reportedShells;
            Dictionary<string, string> reportedDocumentShellKeys;
            HashSet<string> reportedBagShellKeys;
            if (!TryCollectNestedCustodyDocuments(
                    candidate, () => IsOperationV3LeasePassiveCurrent(lease),
                    out reportedDocuments, out occurrences) ||
                !TryCollectNestedChestShells(
                    candidate, () => IsOperationV3LeasePassiveCurrent(lease),
                    out reportedShells, out reportedDocumentShellKeys,
                    out reportedBagShellKeys) ||
                !IsNestedChestCustodyCheckpointPlanCurrent(plan, lease))
                return plan;
            if (!TryAttachNestedChestShellKeys(
                    occurrences, reportedDocumentShellKeys))
                return plan;

            var next = sameState
                ? CloneNestedChestCustodyState(existing)
                : new NestedChestCustodyState
                {
                    Actor = candidate.Actor,
                    Session = lease.Session
                };
            var shellStockBeforeCheckpoint = new Dictionary<string, int>(
                next.AvailableShells, StringComparer.Ordinal);
            var touchedShellsBeforeCheckpoint = new HashSet<string>(
                next.TouchedShells, StringComparer.Ordinal);

            bool priorAdmission = previousCheckpoint?.Value != null &&
                ReferenceEquals(previousCheckpoint.Value.Session, lease.Session) &&
                SameCharacterContinuation(
                    previousCheckpoint.Value.Actor, candidate.Actor);
            bool baselineWillSeed = sameState
                ? !next.BaselineSeeded
                : !priorAdmission;
            var verifiedBagAcquisitionAdditions =
                new Dictionary<string, int>(StringComparer.Ordinal);
            var witnessedBagShellKeys =
                new HashSet<string>(StringComparer.Ordinal);
            var witnessedRootOccurrences =
                new HashSet<string>(StringComparer.Ordinal);
            if (!TryApplyBagAcquisitionWitnesses(
                    plan, next, candidate, reportedDocumentShellKeys,
                    reportedBagShellKeys,
                    baselineWillSeed && reportedDocuments.Count <=
                        MaxNestedChestCustodyDocuments,
                    verifiedBagAcquisitionAdditions,
                    witnessedBagShellKeys,
                    witnessedRootOccurrences,
                    () => IsNestedChestCustodyCheckpointPlanCurrent(plan, lease)))
                return plan;

            foreach (string bagShellKey in reportedBagShellKeys)
            {
                if (next.ProtectedBagShellKeys.Contains(bagShellKey))
                    continue;
                if (next.ProtectedBagShellKeys.Count >=
                    MaxNestedChestCustodyDocuments)
                {
                    next.Overflowed = true;
                    break;
                }
                next.ProtectedBagShellKeys.Add(bagShellKey);
            }

            if (sameState && next.BaselineSeeded)
            {
                foreach (string bagShellKey in next.ProtectedBagShellKeys)
                {
                    // A newly reported, unrelated shell type has no prior
                    // custody line to reconcile. Keep the existing clean
                    // checkpoint admission for that key; clamp only a shell
                    // whose quantity already has host history.
                    bool hasPriorCustody =
                        next.AvailableShells.ContainsKey(bagShellKey) ||
                        next.TouchedShells.Contains(bagShellKey);
                    bool hasWitness = witnessedBagShellKeys.Contains(bagShellKey);
                    if (!hasPriorCustody && !hasWitness)
                        continue;
                    int reported = reportedShells.TryGetValue(
                        bagShellKey, out int reportedCount) ? reportedCount : 0;
                    int available = next.AvailableShells.TryGetValue(
                        bagShellKey, out int availableCount) ? availableCount : 0;
                    int verifiedAdditions = verifiedBagAcquisitionAdditions.TryGetValue(
                        bagShellKey, out int additionCount) ? additionCount : 0;
                    int maximum = available > int.MaxValue - verifiedAdditions
                        ? int.MaxValue
                        : available + verifiedAdditions;
                    reportedShells[bagShellKey] = Math.Min(reported, maximum);
                }
            }

            if (!sameState)
            {
                if (!priorAdmission && reportedDocuments.Count <=
                        MaxNestedChestCustodyDocuments)
                {
                    foreach (KeyValuePair<string, int> document in reportedDocuments)
                        next.AvailableDocuments[document.Key] = document.Value;
                    next.BaselineSeeded = true;
                }
                else
                {
                    next.Overflowed = reportedDocuments.Count >
                        MaxNestedChestCustodyDocuments;
                }
                if (!next.Overflowed)
                {
                    foreach (KeyValuePair<string, int> shell in reportedShells)
                        next.AvailableShells[shell.Key] = shell.Value;
                    foreach (KeyValuePair<string, int> document in reportedDocuments)
                        if (reportedDocumentShellKeys.TryGetValue(
                                document.Key, out string shellKey))
                            next.DocumentShellKeys[document.Key] = shellKey;
                }
            }
            else if (!next.BaselineSeeded)
            {
                if (reportedDocuments.Count > MaxNestedChestCustodyDocuments)
                    next.Overflowed = true;
                foreach (KeyValuePair<string, int> reported in reportedDocuments)
                {
                    // A refused exact withdrawal and a committed host movement
                    // can precede the first checkpoint. Preserve those touched
                    // counts while using this first clean report only to seed
                    // unrelated documents.
                    if (!next.TouchedDocuments.Contains(reported.Key))
                        next.AvailableDocuments[reported.Key] = reported.Value;
                    else if (!next.AvailableDocuments.ContainsKey(reported.Key))
                        next.AvailableDocuments[reported.Key] = 0;
                }
                foreach (KeyValuePair<string, int> reported in reportedShells)
                {
                    if (!next.TouchedShells.Contains(reported.Key))
                        next.AvailableShells[reported.Key] = reported.Value;
                    else if (!next.AvailableShells.ContainsKey(reported.Key))
                        next.AvailableShells[reported.Key] = 0;
                }
                foreach (KeyValuePair<string, int> reported in reportedDocuments)
                    if (reportedDocumentShellKeys.TryGetValue(
                            reported.Key, out string shellKey))
                        next.DocumentShellKeys[reported.Key] = shellKey;
                next.BaselineSeeded = true;
            }
            else
            {
                if (reportedDocuments.Count > MaxNestedChestCustodyDocuments)
                    next.Overflowed = true;

                // Mono's net46 Dictionary enumerator throws when an existing
                // value is updated during foreach. Iterate a detached entry
                // snapshot, then apply the reconciled values to the live map.
                var existingDocuments = new List<KeyValuePair<string, int>>(
                    next.AvailableDocuments);
                foreach (KeyValuePair<string, int> existingDocument in
                         existingDocuments)
                {
                    if (next.TouchedDocuments.Contains(existingDocument.Key))
                        continue;
                    next.AvailableDocuments[existingDocument.Key] =
                        reportedDocuments.TryGetValue(
                            existingDocument.Key, out int count) ? count : 0;
                }
                // A checkpoint can reconcile unrelated, untouched inventory
                // and report new documents after ordinary local acquisitions.
                // It cannot raise any exact subtree or ancestor document the
                // host has already spent or refused.
                foreach (KeyValuePair<string, int> reported in reportedDocuments)
                    if (!next.AvailableDocuments.ContainsKey(reported.Key))
                        next.AvailableDocuments.Add(
                            reported.Key,
                            next.TouchedDocuments.Contains(reported.Key) ||
                            reportedDocumentShellKeys.TryGetValue(
                                reported.Key, out string shellKey) &&
                                next.TouchedShells.Contains(shellKey)
                                ? 0
                                : reported.Value);

                var existingShells = new List<KeyValuePair<string, int>>(
                    next.AvailableShells);
                foreach (KeyValuePair<string, int> existingShell in existingShells)
                {
                    if (next.TouchedShells.Contains(existingShell.Key))
                        continue;
                    next.AvailableShells[existingShell.Key] =
                        reportedShells.TryGetValue(
                            existingShell.Key, out int count) ? count : 0;
                }
                foreach (KeyValuePair<string, int> reported in reportedShells)
                    if (!next.AvailableShells.ContainsKey(reported.Key))
                        next.AvailableShells.Add(
                            reported.Key,
                            next.TouchedShells.Contains(reported.Key)
                                ? 0
                                : reported.Value);
                foreach (KeyValuePair<string, int> reported in reportedDocuments)
                    if (!next.DocumentShellKeys.ContainsKey(reported.Key) &&
                        reportedDocumentShellKeys.TryGetValue(
                            reported.Key, out string shellKey))
                        next.DocumentShellKeys[reported.Key] = shellKey;
            }

            // A confirmed acquisition is new stock, not merely permission to
            // report one extra occurrence. For a shell already touched by a
            // deposit or refusal, preserve its exact prior stock and credit
            // only the newly settled shell. Untouched stock was reconciled
            // from the bounded report above, capped by the same verified
            // additions.
            foreach (KeyValuePair<string, int> addition in
                     verifiedBagAcquisitionAdditions)
            {
                if (!touchedShellsBeforeCheckpoint.Contains(addition.Key))
                    continue;
                int prior = shellStockBeforeCheckpoint.TryGetValue(
                    addition.Key, out int priorCount) ? priorCount : 0;
                if (addition.Value <= 0 || prior > int.MaxValue - addition.Value)
                    return plan;
                next.AvailableShells[addition.Key] = prior + addition.Value;
                next.TouchedShells.Add(addition.Key);
            }

            if (!RebaseNestedChestDocumentsForMatchedShells(
                    next, reportedDocuments, reportedShells,
                    reportedDocumentShellKeys, lease))
                return plan;

            next.CheckpointRevision = candidate.Revision;
            if (!sameState || existing.CheckpointRevision != candidate.Revision)
                next.RetiredCheckpointOccurrences.Clear();
            if (next.AvailableDocuments.Count > MaxNestedChestCustodyDocuments)
                next.Overflowed = true;
            if (next.AvailableShells.Count > MaxNestedChestCustodyDocuments ||
                next.DocumentShellKeys.Count > MaxNestedChestCustodyDocuments)
                next.Overflowed = true;
            if (!RetireWithdrawalReceiptsAndFenceOverreportedPaths(
                    next, reportedDocuments, reportedShells,
                    occurrences, lease))
                return plan;
            if (!IsNestedChestCustodyCheckpointPlanCurrent(plan, lease))
                return plan;

            if (next.MutationGeneration == long.MaxValue)
                next.Overflowed = true;
            else
                next.MutationGeneration++;

            plan.NextState = next;
            plan.ReadyToPublish = true;
            return plan;
        }

        private bool TryApplyBagAcquisitionWitnesses(
            NestedChestCustodyCheckpointPlan plan,
            NestedChestCustodyState next,
            RemotePersonalInventoryCheckpoint candidate,
            Dictionary<string, string> reportedDocumentShellKeys,
            HashSet<string> reportedBagShellKeys,
            bool baselineWillSeed,
            Dictionary<string, int> verifiedAdditions,
            HashSet<string> witnessedBagShellKeys,
            HashSet<string> witnessedRootOccurrences,
            Func<bool> isCurrent)
        {
            if (plan == null || next == null || candidate?.Inventory == null ||
                reportedDocumentShellKeys == null || reportedBagShellKeys == null ||
                verifiedAdditions == null || witnessedBagShellKeys == null ||
                witnessedRootOccurrences == null ||
                candidate.BagAcquisitions == null ||
                candidate.BagAcquisitions.Count >
                    InventoryOperationV3Codec.MaxPersonalBagAcquisitionWitnesses ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            foreach (InventoryOperationV3Codec.PersonalBagAcquisitionWitness witness in
                     candidate.BagAcquisitions)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
                if (witness == null ||
                    !InventoryOperationV3Codec.IsSaneBagAcquisitionDropId(
                        witness.DropId))
                    continue;

                List<Item> roots = witness.RootSecondary
                    ? candidate.Inventory.secondary_inventory
                    : candidate.Inventory.inventory;
                if (roots == null || witness.RootIndex >= roots.Count)
                    continue;
                Item bag = roots[witness.RootIndex];
                string rootOccurrence = string.Concat(
                    witness.RootSecondary ? "S" : "P",
                    witness.RootIndex.ToString("X4", CultureInfo.InvariantCulture));
                if (!witnessedRootOccurrences.Add(rootOccurrence))
                    continue;
                if (!DropPlacementPolicy.IsNativeBagShell(bag, isCurrent) ||
                    !TrySerializePersonalNativeBagShell(
                        bag, isCurrent, out string candidateShellJson) ||
                    !TrySerializeNestedChestMoveItem(
                        bag, isCurrent, out string campaignItemJson) ||
                    !TryCreateNestedChestShellDocument(
                        bag, campaignItemJson, isCurrent, out string shellKey) ||
                    string.IsNullOrEmpty(shellKey) ||
                    !reportedBagShellKeys.Contains(shellKey) ||
                    !reportedDocumentShellKeys.TryGetValue(
                        campaignItemJson, out string reportedShellKey) ||
                    !string.Equals(
                        shellKey, reportedShellKey, StringComparison.Ordinal) ||
                    !IsCurrentOrUnscoped(isCurrent))
                    continue;

                witnessedBagShellKeys.Add(shellKey);

                string binding = string.Concat(
                    witness.RootSecondary ? "S" : "P",
                    witness.RootIndex.ToString("X4", CultureInfo.InvariantCulture),
                    ":", candidateShellJson);
                if (next.BagAcquisitionWitnessBindings.TryGetValue(
                        witness.DropId, out string previousBinding) &&
                    !string.Equals(previousBinding, binding, StringComparison.Ordinal))
                    continue;

                bool wasSpent = next.SpentBagAcquisitionDropIds.Contains(witness.DropId);
                bool wasConfirmed = next.ConfirmedBagAcquisitionDropIds.Contains(witness.DropId);
                object settlementProof = null;
                bool hasCurrentSettlement =
                    CombatSync.TryGetConfirmedBagDropSettlement(
                        plan.ActorSteamId, plan.Actor, plan.Session,
                        witness.DropId, bag.id, bag.value,
                        out settlementProof) &&
                    CombatSync.IsConfirmedBagDropSettlementCurrent(settlementProof) &&
                    CombatSync.TryCreateConfirmedBagDropNativeCopy(
                        settlementProof, bag.id, out Item expectedNativeBagCopy) &&
                    TrySerializePersonalCheckpointItem(
                        expectedNativeBagCopy, isCurrent,
                        out string expectedNativeItemJson, out string _) &&
                    string.Equals(witness.ItemJson, expectedNativeItemJson,
                        StringComparison.Ordinal) &&
                    TrySerializePersonalNativeBagShell(
                        expectedNativeBagCopy, isCurrent,
                        out string expectedNativeShellJson) &&
                    string.Equals(candidateShellJson, expectedNativeShellJson,
                        StringComparison.Ordinal) &&
                    IsCurrentOrUnscoped(isCurrent);

                // Phase A item 6: a purchased bag is proved the same way by the host's own
                // record of the sale it decided for this payer: the bag the payer bought, once.
                VendorSaleClaim saleClaim = null;
                bool hasCurrentSale = !hasCurrentSettlement &&
                    TryTakeVendorSaleClaim(plan, witness, bag, isCurrent, out saleClaim);
                bool hasCurrentProof = hasCurrentSettlement || hasCurrentSale;

                if (wasConfirmed)
                {
                    if (!plan.ConfirmedBagDropIds.Contains(witness.DropId))
                        plan.ConfirmedBagDropIds.Add(witness.DropId);
                    continue;
                }

                if (!wasSpent && !hasCurrentProof && !baselineWillSeed)
                    continue;

                if (!next.BagAcquisitionWitnessBindings.ContainsKey(witness.DropId))
                {
                    if (next.BagAcquisitionWitnessBindings.Count >=
                        MaxBagAcquisitionWitnessReceipts)
                    {
                        next.Overflowed = true;
                        continue;
                    }
                    next.BagAcquisitionWitnessBindings.Add(witness.DropId, binding);
                }
                if (!wasSpent)
                {
                    if (next.SpentBagAcquisitionDropIds.Count >=
                        MaxBagAcquisitionWitnessReceipts)
                    {
                        next.Overflowed = true;
                        continue;
                    }
                    next.SpentBagAcquisitionDropIds.Add(witness.DropId);
                }

                if (!hasCurrentProof)
                    continue;
                if (next.ConfirmedBagAcquisitionDropIds.Count >=
                    MaxBagAcquisitionWitnessReceipts)
                {
                    next.Overflowed = true;
                    continue;
                }
                next.ConfirmedBagAcquisitionDropIds.Add(witness.DropId);
                if (plan.ConfirmedBagDropIds.Count <
                    InventoryOperationV3Codec.MaxPersonalBagAcquisitionWitnesses)
                    plan.ConfirmedBagDropIds.Add(witness.DropId);
                if (saleClaim != null)
                    plan.SaleClaims.Add(saleClaim);
                else
                    plan.BagSettlementProofs.Add(settlementProof);

                // The first clean personal report is the native-owned stock
                // baseline. A witness present there is already represented by
                // that stock; only a later, current-session settlement can add
                // one shell beyond the established baseline. A sale that an
                // earlier session already committed adds nothing here: its bag
                // was covered there, and this session's baseline holds it.
                if (!wasSpent && next.BaselineSeeded && !baselineWillSeed && saleClaim?.Commits != false)
                {
                    if (verifiedAdditions.TryGetValue(
                            shellKey, out int oldCount))
                    {
                        if (oldCount == int.MaxValue)
                        {
                            next.Overflowed = true;
                            continue;
                        }
                        verifiedAdditions[shellKey] = oldCount + 1;
                    }
                    else
                    {
                        verifiedAdditions.Add(shellKey, 1);
                    }
                }
            }
            return IsCurrentOrUnscoped(isCurrent);
        }

        /// <summary>
        /// The host's proof for a purchased bag: the sale it decided for this very payer, in
        /// this session's book, read on the book's own clock, still at the state the claim is
        /// taken on. The witness id must be the payer's own sale and the bag the one purchased
        /// bag; the book itself refuses a refunded or another payer's sale.
        /// </summary>
        private bool TryTakeVendorSaleClaim(
            NestedChestCustodyCheckpointPlan plan,
            InventoryOperationV3Codec.PersonalBagAcquisitionWitness witness,
            Item bag,
            Func<bool> isCurrent,
            out VendorSaleClaim claim)
        {
            claim = null;
            VendorSaleBook sales = VendorSaleCreditSource.Current;
            return sales != null && plan.Session != null && sales.SessionEpoch == plan.Session.Epoch &&
                IsCurrentOrUnscoped(isCurrent) &&
                sales.TryGetCreditClaim(plan.ActorSteamId, witness.DropId, bag.id, bag.value,
                    VendorSaleCreditSource.Now, out claim) &&
                claim != null && claim.IsCurrent && IsCurrentOrUnscoped(isCurrent);
        }

        /// <summary>
        /// Publishes the purchased-bag commits of an accepted checkpoint beside its custody
        /// state, so the credit and the commit stand or fall together. Each claim names its own
        /// book's record for the authenticated sender's actor, and a claim that went stale in
        /// between is refused by the book and changes nothing.
        /// </summary>
        private void CommitVendorSales(NestedChestCustodyCheckpointPlan plan)
        {
            if (plan?.SaleClaims == null || plan.SaleClaims.Count == 0)
                return;
            VendorSaleBook sales = VendorSaleCreditSource.Current;
            if (sales == null)
                return;
            float now = VendorSaleCreditSource.Now;
            foreach (object claim in plan.SaleClaims)
                sales.TryCommit(claim as VendorSaleClaim, now);
        }

        /// <summary>
        /// True while every sale claim of the plan is still the claim of a sale in the state it
        /// was taken on. Null is the empty list; a claim of a refunded sale went stale.
        /// </summary>
        private static bool VendorSaleClaimsAreCurrent(List<object> claims)
        {
            if (claims == null)
                return true;
            if (claims.Count > InventoryOperationV3Codec.MaxPersonalBagAcquisitionWitnesses)
                return false;
            foreach (object claim in claims)
                if (!(claim is VendorSaleClaim sale) || !sale.IsCurrent)
                    return false;
            return true;
        }

        private bool IsNestedChestCustodyCheckpointPlanCurrent(
            NestedChestCustodyCheckpointPlan plan,
            OperationV3Lease lease)
        {
            if (plan == null || lease == null || plan.Candidate == null ||
                plan.ActorSteamId == 0UL ||
                !ReferenceEquals(plan.Session, lease.Session) ||
                !SameCharacterContinuation(plan.Actor, lease.SenderContinuation) ||
                !ReferenceEquals(plan.Candidate.Session, lease.Session) ||
                !IsPersonalCheckpointPinCurrent(
                    remotePersonalInventoryCheckpoints,
                    plan.ActorSteamId, plan.PreviousCheckpoint) ||
                !IsOperationV3LeasePassiveCurrent(lease))
                return false;
            if (plan.BagSettlementProofs == null ||
                plan.BagSettlementProofs.Count >
                    InventoryOperationV3Codec.MaxPersonalBagAcquisitionWitnesses)
                return false;
            foreach (object proof in plan.BagSettlementProofs)
                if (!CombatSync.IsConfirmedBagDropSettlementCurrent(proof))
                    return false;
            if (!VendorSaleClaimsAreCurrent(plan.SaleClaims))
                return false;
            // A later proof's native/session validation can reenter and retire
            // an earlier proof. Finish with a callback-free pass over the
            // entire bounded proof set and the plan's original custody pins.
            return IsNestedChestCustodyCheckpointPlanPassiveCurrent(plan, lease);
        }

        private bool IsNestedChestCustodyCheckpointPlanPassiveCurrent(
            NestedChestCustodyCheckpointPlan plan,
            OperationV3Lease lease)
        {
            if (plan == null || lease == null || plan.Candidate == null ||
                plan.ActorSteamId == 0UL ||
                !ReferenceEquals(plan.Session, lease.Session) ||
                !SameCharacterContinuation(plan.Actor, lease.SenderContinuation) ||
                !ReferenceEquals(plan.Candidate.Session, lease.Session) ||
                !IsPersonalCheckpointPinCurrent(
                    remotePersonalInventoryCheckpoints,
                    plan.ActorSteamId, plan.PreviousCheckpoint) ||
                !IsOperationV3LeasePassiveCurrent(lease) ||
                plan.BagSettlementProofs == null ||
                plan.BagSettlementProofs.Count >
                    InventoryOperationV3Codec.MaxPersonalBagAcquisitionWitnesses)
                return false;
            foreach (object proof in plan.BagSettlementProofs)
                if (!CombatSync.IsConfirmedBagDropSettlementPassivelyCurrent(proof))
                    return false;
            // A sale claim is compared against the book's own record: no callback runs here.
            if (!VendorSaleClaimsAreCurrent(plan.SaleClaims))
                return false;
            if (plan.HadPreviousState)
                return nestedChestCustodyByActor.TryGetValue(
                        plan.ActorSteamId, out NestedChestCustodyState current) &&
                    ReferenceEquals(current, plan.PreviousState) &&
                    current.MutationGeneration == plan.PreviousGeneration &&
                    current.Overflowed == plan.PreviousOverflowed;
            return !nestedChestCustodyByActor.ContainsKey(plan.ActorSteamId);
        }

        private bool RebaseNestedChestDocumentsForMatchedShells(
            NestedChestCustodyState state,
            Dictionary<string, int> reportedDocuments,
            Dictionary<string, int> reportedShells,
            Dictionary<string, string> reportedDocumentShellKeys,
            OperationV3Lease lease)
        {
            if (state == null || reportedDocuments == null ||
                reportedShells == null || reportedDocumentShellKeys == null ||
                lease == null || !IsOperationV3LeasePassiveCurrent(lease))
                return false;

            var shellKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (string shellKey in state.AvailableShells.Keys)
                shellKeys.Add(shellKey);
            foreach (string shellKey in reportedShells.Keys)
                shellKeys.Add(shellKey);

            foreach (string shellKey in shellKeys)
            {
                if (!IsOperationV3LeasePassiveCurrent(lease))
                    return false;
                int available = state.AvailableShells.TryGetValue(
                    shellKey, out int currentCount) ? currentCount : 0;
                int reported = reportedShells.TryGetValue(
                    shellKey, out int reportedCount) ? reportedCount : 0;

                // Only an exact multiplicity match identifies that the report
                // describes the same number of already-held shells. A lower
                // checkpoint may predate a withdrawal and must not erase its
                // receipt; a higher one cannot mint shells. When counts match,
                // child rearrangement can safely replace old full-tree shapes
                // with the report's exact shapes for these shells.
                if (available != reported)
                    continue;

                var previousDocuments = new List<string>();
                foreach (KeyValuePair<string, string> entry in
                         state.DocumentShellKeys)
                    if (string.Equals(
                            entry.Value, shellKey, StringComparison.Ordinal))
                        previousDocuments.Add(entry.Key);
                foreach (string document in previousDocuments)
                {
                    if (!state.AvailableDocuments.ContainsKey(document))
                    {
                        if (state.AvailableDocuments.Count >=
                            MaxNestedChestCustodyDocuments)
                        {
                            state.Overflowed = true;
                            return true;
                        }
                        state.AvailableDocuments.Add(document, 0);
                    }
                    state.AvailableDocuments[document] = 0;
                    if (state.TouchedShells.Contains(shellKey))
                        state.TouchedDocuments.Add(document);
                }

                foreach (KeyValuePair<string, string> reportedDocument in
                         reportedDocumentShellKeys)
                {
                    if (!string.Equals(
                            reportedDocument.Value, shellKey,
                            StringComparison.Ordinal))
                        continue;
                    if (!reportedDocuments.TryGetValue(
                            reportedDocument.Key, out int documentCount))
                        return false;
                    if (!state.AvailableDocuments.ContainsKey(
                            reportedDocument.Key))
                    {
                        if (state.AvailableDocuments.Count >=
                            MaxNestedChestCustodyDocuments)
                        {
                            state.Overflowed = true;
                            return true;
                        }
                        state.AvailableDocuments.Add(
                            reportedDocument.Key, 0);
                    }
                    state.AvailableDocuments[reportedDocument.Key] =
                        documentCount;
                    state.DocumentShellKeys[reportedDocument.Key] = shellKey;
                    if (state.TouchedShells.Contains(shellKey))
                        state.TouchedDocuments.Add(reportedDocument.Key);
                }
            }
            return IsOperationV3LeasePassiveCurrent(lease);
        }

        private bool RetireWithdrawalReceiptsAndFenceOverreportedPaths(
            NestedChestCustodyState state,
            Dictionary<string, int> reportedDocuments,
            Dictionary<string, int> reportedShells,
            List<NestedChestCheckpointOccurrence> occurrences,
            OperationV3Lease lease)
        {
            if (state == null || reportedDocuments == null ||
                reportedShells == null ||
                occurrences == null || lease == null ||
                !IsOperationV3LeasePassiveCurrent(lease))
                return false;

            // A checkpoint cannot identify which of its exact trees came from
            // any earlier standalone withdrawal receipt, including when only a
            // parent/child edge changed. Retire all prior receipt capabilities
            // atomically with publication while keeping their confirmed counts
            // in AvailableDocuments. Before this report, receipt witnesses are
            // still usable; afterward, only paths in this and later checkpoints
            // can spend those counts.
            state.Withdrawals.Clear();

            // If a report contains more of a document than the host has
            // unspent custody for, it is stale or optimistic. Byte-identical
            // roots leave no safe way to choose which occurrence is valid, so
            // retire that occurrence and every overlapping ancestor/descendant
            // path for this checkpoint revision. A later fresh checkpoint can
            // establish paths again only when its counts match host custody.
            foreach (KeyValuePair<string, int> reported in reportedDocuments)
            {
                if (!IsOperationV3LeasePassiveCurrent(lease))
                    return false;
                int available = state.AvailableDocuments.TryGetValue(
                    reported.Key, out int count) ? count : 0;
                if (reported.Value <= available) continue;

                var conflictingKeys = new List<string>();
                foreach (NestedChestCheckpointOccurrence occurrence in occurrences)
                    if (occurrence != null && string.Equals(
                            occurrence.ItemJson, reported.Key,
                            StringComparison.Ordinal))
                        conflictingKeys.Add(occurrence.Key);
                foreach (string conflictingKey in conflictingKeys)
                    foreach (NestedChestCheckpointOccurrence occurrence in occurrences)
                        if (occurrence != null &&
                            NestedChestCheckpointOccurrencesConflict(
                                conflictingKey, occurrence.Key))
                            state.RetiredCheckpointOccurrences.Add(occurrence.Key);
            }

            // A full parent document can remain in the exact-document map
            // after that item's shell changed from P[C] to empty P. Shell
            // multiplicity is independent of child arrangement, so overreport
            // retires the whole occurrence and any overlapping path.
            foreach (KeyValuePair<string, int> reported in reportedShells)
            {
                if (!IsOperationV3LeasePassiveCurrent(lease))
                    return false;
                int available = state.AvailableShells.TryGetValue(
                    reported.Key, out int count) ? count : 0;
                if (reported.Value <= available) continue;

                var conflictingKeys = new List<string>();
                foreach (NestedChestCheckpointOccurrence occurrence in occurrences)
                    if (occurrence != null && string.Equals(
                            occurrence.ShellKey, reported.Key,
                            StringComparison.Ordinal))
                        conflictingKeys.Add(occurrence.Key);
                foreach (string conflictingKey in conflictingKeys)
                    foreach (NestedChestCheckpointOccurrence occurrence in occurrences)
                        if (occurrence != null &&
                            NestedChestCheckpointOccurrencesConflict(
                                conflictingKey, occurrence.Key))
                            state.RetiredCheckpointOccurrences.Add(occurrence.Key);
            }
            return IsOperationV3LeasePassiveCurrent(lease);
        }

        private static string BuildNestedChestCheckpointOccurrenceKey(
            uint revision,
            bool rootSecondary,
            ushort rootIndex,
            byte[] pathListKinds,
            ushort[] pathIndices)
        {
            var key = new StringBuilder();
            key.Append(revision.ToString("X8", CultureInfo.InvariantCulture));
            key.Append(rootSecondary ? 'S' : 'P');
            key.Append(rootIndex.ToString("X4", CultureInfo.InvariantCulture));
            if (pathListKinds == null || pathIndices == null ||
                pathListKinds.Length != pathIndices.Length)
                return string.Empty;
            for (int edge = 0; edge < pathListKinds.Length; edge++)
            {
                key.Append(pathListKinds[edge] == 1U ? 'S' : 'P');
                key.Append(pathIndices[edge].ToString(
                    "X4", CultureInfo.InvariantCulture));
            }
            return key.ToString();
        }

        private static bool NestedChestCheckpointOccurrencesConflict(
            string left,
            string right)
        {
            const int rootKeyLength = 13;
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right) ||
                left.Length < rootKeyLength || right.Length < rootKeyLength ||
                !string.Equals(
                    left.Substring(0, rootKeyLength),
                    right.Substring(0, rootKeyLength),
                    StringComparison.Ordinal))
                return false;
            return left.StartsWith(right, StringComparison.Ordinal) ||
                right.StartsWith(left, StringComparison.Ordinal);
        }

        private static void BumpNestedChestCustodyMutationGeneration(
            NestedChestCustodyState state)
        {
            if (state == null) return;
            if (state.MutationGeneration < long.MaxValue)
                state.MutationGeneration++;
            else
                state.Overflowed = true;
        }

        private static NestedChestCustodyState CloneNestedChestCustodyState(
            NestedChestCustodyState source)
        {
            var clone = new NestedChestCustodyState
            {
                Actor = source.Actor,
                Session = source.Session,
                CheckpointRevision = source.CheckpointRevision,
                BaselineSeeded = source.BaselineSeeded,
                Overflowed = source.Overflowed,
                MutationGeneration = source.MutationGeneration,
                LastWithdrawalOperationId = source.LastWithdrawalOperationId
            };
            foreach (KeyValuePair<string, int> entry in source.AvailableDocuments)
                clone.AvailableDocuments.Add(entry.Key, entry.Value);
            foreach (string document in source.TouchedDocuments)
                clone.TouchedDocuments.Add(document);
            foreach (KeyValuePair<string, int> entry in source.AvailableShells)
                clone.AvailableShells.Add(entry.Key, entry.Value);
            foreach (string shell in source.TouchedShells)
                clone.TouchedShells.Add(shell);
            foreach (string shell in source.ProtectedBagShellKeys)
                clone.ProtectedBagShellKeys.Add(shell);
            foreach (string dropId in source.SpentBagAcquisitionDropIds)
                clone.SpentBagAcquisitionDropIds.Add(dropId);
            foreach (string dropId in source.ConfirmedBagAcquisitionDropIds)
                clone.ConfirmedBagAcquisitionDropIds.Add(dropId);
            foreach (KeyValuePair<string, string> entry in
                     source.BagAcquisitionWitnessBindings)
                clone.BagAcquisitionWitnessBindings.Add(entry.Key, entry.Value);
            foreach (KeyValuePair<string, string> entry in source.DocumentShellKeys)
                clone.DocumentShellKeys.Add(entry.Key, entry.Value);
            foreach (string occurrence in source.RetiredCheckpointOccurrences)
                clone.RetiredCheckpointOccurrences.Add(occurrence);
            foreach (KeyValuePair<uint, NestedChestWithdrawalReceipt> entry in
                     source.Withdrawals)
                clone.Withdrawals.Add(entry.Key, entry.Value);
            foreach (KeyValuePair<uint, NestedChestCustodyReservation> entry in
                     source.Reservations)
                clone.Reservations.Add(entry.Key, entry.Value);
            return clone;
        }

        private NestedChestCustodyState GetNestedChestCustodyState(
            CharacterHandleContinuation actor,
            ActorOperationSessionBinding session,
            ulong actorSteamId,
            bool createForAcceptedWithdrawal)
        {
            if (actor == null || actorSteamId == 0UL || session == null)
                return null;
            if (nestedChestCustodyByActor.TryGetValue(
                    actorSteamId, out NestedChestCustodyState state) &&
                ReferenceEquals(state.Session, session) &&
                SameCharacterContinuation(state.Actor, actor))
                return state;
            if (!createForAcceptedWithdrawal)
                return null;
            state = new NestedChestCustodyState
            {
                Actor = actor,
                Session = session,
                BaselineSeeded = false
            };
            nestedChestCustodyByActor[actorSteamId] = state;
            return state;
        }

        private void AnchorNestedChestCustodyDocuments(
            CharacterHandleContinuation actor,
            ActorOperationSessionBinding session,
            ulong actorSteamId,
            Dictionary<string, int> documents,
            Dictionary<string, int> shells,
            Dictionary<string, string> documentShellKeys)
        {
            if (documents == null || shells == null ||
                documentShellKeys == null || actor == null ||
                session == null || actorSteamId == 0UL)
                return;
            NestedChestCustodyState state = GetNestedChestCustodyState(
                actor, session, actorSteamId, createForAcceptedWithdrawal: true);
            if (state == null) return;
            foreach (string document in documents.Keys)
            {
                if (!state.AvailableDocuments.ContainsKey(document))
                {
                    if (state.AvailableDocuments.Count >= MaxNestedChestCustodyDocuments)
                    {
                        state.Overflowed = true;
                        break;
                    }
                    state.AvailableDocuments.Add(document, 0);
                }
                if (state.TouchedDocuments.Count >= MaxNestedChestCustodyDocuments &&
                    !state.TouchedDocuments.Contains(document))
                {
                    state.Overflowed = true;
                    break;
                }
                state.TouchedDocuments.Add(document);
                if (documentShellKeys.TryGetValue(
                        document, out string shellKey))
                    state.DocumentShellKeys[document] = shellKey;
            }
            foreach (string shell in shells.Keys)
            {
                if (!state.AvailableShells.ContainsKey(shell))
                {
                    if (state.AvailableShells.Count >=
                        MaxNestedChestCustodyDocuments)
                    {
                        state.Overflowed = true;
                        break;
                    }
                    state.AvailableShells.Add(shell, 0);
                }
                if (state.TouchedShells.Count >= MaxNestedChestCustodyDocuments &&
                    !state.TouchedShells.Contains(shell))
                {
                    state.Overflowed = true;
                    break;
                }
                state.TouchedShells.Add(shell);
            }
            BumpNestedChestCustodyMutationGeneration(state);
        }

        private bool TryPrepareNestedChestCustodyPlan(
            OperationV3Lease lease,
            InventoryOperationV3Codec.ChestMoveRequest request,
            InventoryOperationV3Codec.NestedChestDepositRequest witness,
            WorldGameObject chest,
            Func<bool> isCurrent,
            out NestedChestCustodyPlan plan,
            out string refusal)
        {
            plan = null;
            refusal = "nested item source is not present in acknowledged custody";
            if (lease == null || request == null || witness == null || chest == null ||
                witness.SourceKind > InventoryOperationV3Codec.NestedChestDepositWithdrawalReceiptSource ||
                !IsCurrentOrUnscoped(isCurrent) ||
                lease.SenderContinuation == null || lease.Session == null)
                return false;

            ulong actorSteamId = lease.SenderContinuation.SteamId;
            if (!nestedChestCustodyByActor.TryGetValue(
                    actorSteamId, out NestedChestCustodyState state) ||
                state.Overflowed ||
                !ReferenceEquals(state.Session, lease.Session) ||
                !SameCharacterContinuation(state.Actor, lease.SenderContinuation))
            {
                refusal = "nested item custody is unavailable for this actor admission";
                return false;
            }

            RemotePersonalInventoryCheckpoint checkpoint = null;
            NestedChestWithdrawalReceipt receipt = null;
            Item root;
            bool hasRootList;
            bool rootSecondary;
            ushort rootIndex;
            bool checkpointOccurrence = witness.SourceKind ==
                InventoryOperationV3Codec.NestedChestDepositCheckpointSource;
            string sourceOccurrenceKey = null;
            if (checkpointOccurrence)
            {
                if (!remotePersonalInventoryCheckpoints.TryGetValue(
                        actorSteamId, out checkpoint) || checkpoint == null ||
                    !SameCharacterContinuation(
                        checkpoint.Actor, lease.SenderContinuation) ||
                    checkpoint.Revision != witness.CheckpointRevision ||
                    state.CheckpointRevision != witness.CheckpointRevision)
                {
                    refusal = "nested deposit checkpoint revision is stale or unconfirmed";
                    return false;
                }
                root = checkpoint.Inventory;
                hasRootList = true;
                rootSecondary = witness.RootSecondary;
                rootIndex = witness.RootIndex;
                sourceOccurrenceKey = BuildNestedChestCheckpointOccurrenceKey(
                    checkpoint.Revision, rootSecondary, rootIndex,
                    witness.PathListKinds, witness.PathIndices);
                if (string.IsNullOrEmpty(sourceOccurrenceKey))
                {
                    refusal = "nested deposit checkpoint occurrence is invalid";
                    return false;
                }
            }
            else
            {
                if (witness.CheckpointRevision != 0U ||
                    witness.WithdrawalReceiptOperationId == 0U ||
                    !state.Withdrawals.TryGetValue(
                        witness.WithdrawalReceiptOperationId, out receipt) ||
                    receipt == null ||
                    receipt.OperationId != witness.WithdrawalReceiptOperationId ||
                    !ReferenceEquals(receipt.Session, lease.Session) ||
                    !SameCharacterContinuation(
                        receipt.Actor, lease.SenderContinuation))
                {
                    refusal = "nested deposit withdrawal receipt is unavailable or already spent";
                    return false;
                }
                root = receipt.Root;
                hasRootList = false;
                rootSecondary = false;
                rootIndex = 0;
            }

            if (root == null || !TryResolveNestedChestWitnessPath(
                    root, hasRootList, rootSecondary, rootIndex,
                    witness.PathListKinds, witness.PathIndices, isCurrent,
                    out Item selected, out List<Item> ancestors,
                    out List<Item> selectedList, out int selectedIndex) ||
                selected == null || selected.IsEmpty() ||
                selected.value != request.Count || request.Count <= 0 ||
                request.Count > 100000 ||
                !TrySerializeNestedChestMoveItem(
                    selected, isCurrent, out string selectedJson) ||
                !string.Equals(selectedJson, request.ItemJson, StringComparison.Ordinal) ||
                !IsCurrentOrUnscoped(isCurrent))
            {
                refusal = "nested deposit path does not name the exact whole item tree";
                return false;
            }

            if (receipt != null &&
                (!TrySerializeNestedChestMoveItem(
                    receipt.Root, isCurrent, out string receiptRootJson) ||
                 !string.Equals(
                     receiptRootJson, receipt.RootJson, StringComparison.Ordinal) ||
                 !IsCurrentOrUnscoped(isCurrent)))
            {
                refusal = "nested withdrawal receipt tree changed before the deposit";
                return false;
            }

            if (!TryCollectNestedCustodyDocuments(
                    selected, isCurrent, out Dictionary<string, int> debitDocuments))
            {
                refusal = "nested deposit subtree could not be proved";
                return false;
            }
            if (!TryCollectNestedChestShells(
                    selected, isCurrent, out Dictionary<string, int> debitShells,
                    out Dictionary<string, string> _))
            {
                refusal = "nested deposit shell custody could not be proved";
                return false;
            }
            var ancestorDocuments = new List<string>();
            var ancestorShellKeys = new List<string>();
            for (int index = 0; index < ancestors.Count; index++)
            {
                if (!TrySerializeNestedChestMoveItem(
                        ancestors[index], isCurrent, out string ancestorJson) ||
                    string.IsNullOrEmpty(ancestorJson) ||
                    !TryCreateNestedChestShellDocument(
                        ancestors[index], ancestorJson, isCurrent,
                        out string ancestorShellKey) ||
                    !IsCurrentOrUnscoped(isCurrent))
                {
                    refusal = "nested deposit ancestor could not be proved";
                    return false;
                }
                AddNestedCustodyDocumentCount(debitDocuments, ancestorJson, 1);
                ancestorDocuments.Add(ancestorJson);
                ancestorShellKeys.Add(ancestorShellKey);
            }

            if (debitDocuments.Count > MaxNestedChestCustodyDocuments ||
                debitShells.Count > MaxNestedChestCustodyDocuments ||
                !HasUnreservedNestedCustody(
                    state, debitDocuments, debitShells, checkpointOccurrence,
                    sourceOccurrenceKey) ||
                (receipt != null && !HasNestedCustodyCounts(
                    receipt.AvailableDocuments, debitDocuments)) ||
                (receipt != null && !HasNestedCustodyCounts(
                    receipt.AvailableShells, debitShells)))
            {
                refusal = "nested item custody was already spent, refused, or is unavailable";
                return false;
            }
            string sourceRootJson;
            Item sourceRoot = hasRootList
                ? (rootSecondary
                    ? checkpoint.Inventory.secondary_inventory[rootIndex]
                    : checkpoint.Inventory.inventory[rootIndex])
                : receipt.Root;
            if (!TrySerializeNestedChestMoveItem(
                    sourceRoot, isCurrent, out sourceRootJson))
            {
                refusal = "nested deposit source root could not be captured";
                return false;
            }
            Item sourceClone = null;
            var projectedAncestorDocuments =
                new Dictionary<string, int>(StringComparer.Ordinal);
            var projectedAncestorDocumentShellKeys =
                new Dictionary<string, string>(StringComparer.Ordinal);
            if (sourceRoot == null || !IsCurrentOrUnscoped(isCurrent))
            {
                refusal = "nested deposit source root changed during preparation";
                return false;
            }
            // Item.CloneItem is present on the test double but is not part of
            // the game's Item API. Rebuild a detached, bounded tree from the
            // exact document captured above so the custody projection never
            // removes a child from the live personal inventory.
            if (!TryDeserializeNestedChestMoveItem(
                    sourceRootJson, chest, isCurrent,
                    out sourceClone, out string _) ||
                sourceClone == null || !IsCurrentOrUnscoped(isCurrent) ||
                !TrySerializeNestedChestMoveItem(
                    sourceClone, isCurrent, out string cloneRootJson) ||
                !string.Equals(
                    cloneRootJson, sourceRootJson, StringComparison.Ordinal) ||
                !IsCurrentOrUnscoped(isCurrent))
            {
                refusal = "nested deposit source root could not be cloned exactly";
                return false;
            }

            if (witness.PathIndices.Length > 0)
            {
                if (!TryResolveNestedChestWitnessPath(
                        sourceClone, hasRootList: false, rootSecondary: false,
                        rootIndex: 0, witness.PathListKinds,
                        witness.PathIndices, isCurrent,
                        out Item clonedSelected, out List<Item> clonedAncestors,
                        out List<Item> clonedList, out int clonedIndex) ||
                    clonedSelected == null ||
                    clonedIndex < 0 || clonedList == null ||
                    clonedIndex >= clonedList.Count ||
                    !ReferenceEquals(clonedList[clonedIndex], clonedSelected) ||
                    !TrySerializeNestedChestMoveItem(
                        clonedSelected, isCurrent, out string clonedSelectedJson) ||
                    !string.Equals(
                        clonedSelectedJson, selectedJson, StringComparison.Ordinal) ||
                    clonedAncestors.Count != ancestorDocuments.Count)
                {
                    refusal = "nested deposit source path changed while preparing settlement";
                    return false;
                }
                for (int index = 0; index < clonedAncestors.Count; index++)
                {
                    if (!TrySerializeNestedChestMoveItem(
                            clonedAncestors[index], isCurrent,
                            out string clonedAncestorJson) ||
                        !string.Equals(
                            clonedAncestorJson, ancestorDocuments[index],
                            StringComparison.Ordinal) ||
                        !IsCurrentOrUnscoped(isCurrent))
                    {
                        refusal = "nested deposit ancestor changed while preparing settlement";
                        return false;
                    }
                }

                clonedList.RemoveAt(clonedIndex);
                for (int index = 0; index < clonedAncestors.Count; index++)
                {
                    if (!TrySerializeNestedChestMoveItem(
                            clonedAncestors[index], isCurrent,
                            out string projectedJson) ||
                        !TryCreateNestedChestShellDocument(
                            clonedAncestors[index], projectedJson, isCurrent,
                            out string projectedShellKey) ||
                        !string.Equals(
                            projectedShellKey, ancestorShellKeys[index],
                            StringComparison.Ordinal) ||
                        !IsCurrentOrUnscoped(isCurrent))
                    {
                        refusal = "nested deposit remaining tree could not be projected";
                        return false;
                    }
                    if (!string.Equals(
                            projectedJson, ancestorDocuments[index],
                            StringComparison.Ordinal))
                    {
                        AddNestedCustodyDocumentCount(
                            projectedAncestorDocuments, projectedJson, 1);
                        projectedAncestorDocumentShellKeys[projectedJson] =
                            projectedShellKey;
                    }
                }
            }

            if (projectedAncestorDocuments.Count > MaxNestedChestCustodyDocuments ||
                state.AvailableDocuments.Count + projectedAncestorDocuments.Count >
                    MaxNestedChestCustodyDocuments ||
                !IsCurrentOrUnscoped(isCurrent))
            {
                refusal = "nested item custody capacity is exhausted";
                return false;
            }

            plan = new NestedChestCustodyPlan
            {
                State = state,
                Checkpoint = checkpoint,
                Receipt = receipt,
                CheckpointRevision = checkpoint?.Revision ?? 0U,
                DebitDocuments = debitDocuments,
                DebitShells = debitShells,
                ProjectedAncestorDocuments = projectedAncestorDocuments,
                ProjectedAncestorDocumentShellKeys =
                    projectedAncestorDocumentShellKeys,
                SourceRoot = sourceRoot,
                SourceClone = sourceClone,
                SourceRootJson = sourceRootJson,
                SourceKind = witness.SourceKind,
                ReceiptOperationId = witness.WithdrawalReceiptOperationId,
                CheckpointOccurrence = checkpointOccurrence,
                SourceOccurrenceKey = sourceOccurrenceKey,
                OperationId = request.OperationId
            };
            refusal = string.Empty;
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static void AddNestedCustodyDocumentCount(
            Dictionary<string, int> counts,
            string document,
            int amount)
        {
            if (counts.TryGetValue(document, out int previous))
                counts[document] = checked(previous + amount);
            else
                counts.Add(document, amount);
        }

        private static bool HasNestedCustodyCounts(
            Dictionary<string, int> available,
            Dictionary<string, int> required)
        {
            if (available == null || required == null)
                return false;
            foreach (KeyValuePair<string, int> item in required)
                if (!available.TryGetValue(item.Key, out int count) ||
                    count < item.Value)
                    return false;
            return true;
        }

        private static bool HasUnreservedNestedCustody(
            NestedChestCustodyState state,
            Dictionary<string, int> requiredDocuments,
            Dictionary<string, int> requiredShells,
            bool checkpointOccurrence,
            string sourceOccurrenceKey)
        {
            if (state == null || state.Overflowed ||
                !HasNestedCustodyCounts(
                    state.AvailableDocuments, requiredDocuments) ||
                !HasNestedCustodyCounts(
                    state.AvailableShells, requiredShells))
                return false;
            if (checkpointOccurrence)
            {
                if (string.IsNullOrEmpty(sourceOccurrenceKey)) return false;
                foreach (string retired in state.RetiredCheckpointOccurrences)
                    if (NestedChestCheckpointOccurrencesConflict(
                            retired, sourceOccurrenceKey))
                        return false;
            }
            foreach (KeyValuePair<string, int> item in requiredDocuments)
            {
                int reserved = 0;
                foreach (NestedChestCustodyReservation reservation in
                         state.Reservations.Values)
                {
                    if (reservation?.Plan?.DebitDocuments == null ||
                        !reservation.Plan.DebitDocuments.TryGetValue(
                            item.Key, out int count))
                        continue;
                    reserved = checked(reserved + count);
                }
                if (!state.AvailableDocuments.TryGetValue(
                        item.Key, out int available) ||
                    (long)available - reserved < item.Value)
                    return false;
            }
            foreach (KeyValuePair<string, int> item in requiredShells)
            {
                int reserved = 0;
                foreach (NestedChestCustodyReservation reservation in
                         state.Reservations.Values)
                {
                    if (reservation?.Plan?.DebitShells == null ||
                        !reservation.Plan.DebitShells.TryGetValue(
                            item.Key, out int count))
                        continue;
                    reserved = checked(reserved + count);
                }
                if (!state.AvailableShells.TryGetValue(
                        item.Key, out int available) ||
                    (long)available - reserved < item.Value)
                    return false;
            }
            if (checkpointOccurrence)
                foreach (NestedChestCustodyReservation reservation in
                         state.Reservations.Values)
                    if (reservation?.Plan?.CheckpointOccurrence == true &&
                        NestedChestCheckpointOccurrencesConflict(
                            reservation.Plan.SourceOccurrenceKey,
                            sourceOccurrenceKey))
                        return false;
            return true;
        }

        private bool IsNestedChestCustodyPlanCurrent(
            NestedChestCustodyPlan plan,
            OperationV3Lease lease)
        {
            if (plan?.State == null || lease == null ||
                !ReferenceEquals(plan.State.Session, lease.Session) ||
                !SameCharacterContinuation(
                    plan.State.Actor, lease.SenderContinuation) ||
                !nestedChestCustodyByActor.TryGetValue(
                    lease.SenderContinuation.SteamId,
                    out NestedChestCustodyState currentState) ||
                !ReferenceEquals(currentState, plan.State) ||
                plan.State.Overflowed)
                return false;
            if (plan.SourceKind ==
                InventoryOperationV3Codec.NestedChestDepositCheckpointSource)
            {
                return plan.Checkpoint != null &&
                    plan.State.CheckpointRevision == plan.CheckpointRevision &&
                    plan.Checkpoint.Revision == plan.CheckpointRevision &&
                    ReferenceEquals(plan.Checkpoint.Session, lease.Session) &&
                    remotePersonalInventoryCheckpoints.TryGetValue(
                        lease.SenderContinuation.SteamId,
                        out RemotePersonalInventoryCheckpoint currentCheckpoint) &&
                    ReferenceEquals(currentCheckpoint, plan.Checkpoint);
            }
            return plan.Receipt != null &&
                plan.State.Withdrawals.TryGetValue(
                    plan.ReceiptOperationId, out NestedChestWithdrawalReceipt currentReceipt) &&
                ReferenceEquals(currentReceipt, plan.Receipt);
        }

        private bool TryReserveNestedChestCustody(
            NestedChestCustodyPlan plan,
            OperationV3Lease lease)
        {
            if (plan == null || plan.OperationId == 0U ||
                !IsNestedChestCustodyPlanCurrent(plan, lease) ||
                !HasUnreservedNestedCustody(
                    plan.State, plan.DebitDocuments, plan.DebitShells,
                    plan.CheckpointOccurrence, plan.SourceOccurrenceKey) ||
                (plan.Receipt != null && !HasNestedCustodyCounts(
                    plan.Receipt.AvailableDocuments, plan.DebitDocuments)) ||
                (plan.Receipt != null && !HasNestedCustodyCounts(
                    plan.Receipt.AvailableShells, plan.DebitShells)))
                return false;
            if (plan.State.Reservations.ContainsKey(plan.OperationId))
                return false;
            plan.State.Reservations.Add(plan.OperationId,
                new NestedChestCustodyReservation
                {
                    OperationId = plan.OperationId,
                    Plan = plan
                });
            BumpNestedChestCustodyMutationGeneration(plan.State);
            return true;
        }

        private bool CommitNestedChestCustodyReservation(
            NestedChestCustodyPlan plan,
            OperationV3Lease lease)
        {
            if (!IsNestedChestCustodyPlanCurrent(plan, lease) ||
                !plan.State.Reservations.TryGetValue(
                    plan.OperationId, out NestedChestCustodyReservation reservation) ||
                !ReferenceEquals(reservation.Plan, plan) ||
                !HasNestedCustodyCounts(
                    plan.State.AvailableDocuments, plan.DebitDocuments) ||
                !HasNestedCustodyCounts(
                    plan.State.AvailableShells, plan.DebitShells) ||
                (plan.CheckpointOccurrence &&
                 (plan.State.RetiredCheckpointOccurrences.Contains(
                      plan.SourceOccurrenceKey) ||
                  plan.State.CheckpointRevision != plan.CheckpointRevision)))
                return false;

            foreach (KeyValuePair<string, int> item in plan.DebitDocuments)
            {
                int available = plan.State.AvailableDocuments[item.Key];
                plan.State.AvailableDocuments[item.Key] = available - item.Value;
                plan.State.TouchedDocuments.Add(item.Key);
                if (plan.Receipt != null &&
                    plan.Receipt.AvailableDocuments.TryGetValue(
                        item.Key, out int receiptCount))
                    plan.Receipt.AvailableDocuments[item.Key] =
                        Math.Max(0, receiptCount - item.Value);
            }
            foreach (KeyValuePair<string, int> item in plan.DebitShells)
            {
                int available = plan.State.AvailableShells[item.Key];
                plan.State.AvailableShells[item.Key] = available - item.Value;
                plan.State.TouchedShells.Add(item.Key);
                if (plan.Receipt != null &&
                    plan.Receipt.AvailableShells.TryGetValue(
                        item.Key, out int receiptCount))
                    plan.Receipt.AvailableShells[item.Key] =
                        Math.Max(0, receiptCount - item.Value);
            }
            foreach (KeyValuePair<string, int> item in plan.ProjectedAncestorDocuments)
            {
                int available = plan.State.AvailableDocuments.TryGetValue(
                    item.Key, out int old) ? old : 0;
                plan.State.AvailableDocuments[item.Key] = checked(available + item.Value);
                plan.State.TouchedDocuments.Add(item.Key);
                if (plan.ProjectedAncestorDocumentShellKeys.TryGetValue(
                        item.Key, out string shellKey))
                    plan.State.DocumentShellKeys[item.Key] = shellKey;
            }
            plan.State.Reservations.Remove(plan.OperationId);
            if (plan.Receipt != null)
                plan.State.Withdrawals.Remove(plan.ReceiptOperationId);
            else if (plan.CheckpointOccurrence)
                plan.State.RetiredCheckpointOccurrences.Add(
                    plan.SourceOccurrenceKey);
            BumpNestedChestCustodyMutationGeneration(plan.State);
            return true;
        }

        private void ReleaseNestedChestCustodyReservation(
            NestedChestCustodyPlan plan)
        {
            if (plan?.State != null &&
                plan.State.Reservations.TryGetValue(
                    plan.OperationId, out NestedChestCustodyReservation reservation) &&
                ReferenceEquals(reservation.Plan, plan))
            {
                plan.State.Reservations.Remove(plan.OperationId);
                BumpNestedChestCustodyMutationGeneration(plan.State);
            }
        }

        private void CommitAcceptedNestedChestWithdrawalReceipt(
            OperationV3Lease lease,
            uint operationId,
            Item root,
            string rootJson,
            Dictionary<string, int> documents,
            Dictionary<string, int> shells,
            Dictionary<string, string> documentShellKeys)
        {
            CharacterHandleContinuation actor = lease?.SenderContinuation;
            ActorOperationSessionBinding session = lease?.Session;
            if (actor == null || session == null || operationId == 0U ||
                root == null || string.IsNullOrEmpty(rootJson) || documents == null ||
                shells == null || documentShellKeys == null ||
                !CanCommitAcceptedNestedChestWithdrawalReceipt(
                    lease, operationId, documents, shells,
                    documentShellKeys))
                return;
            NestedChestCustodyState state = GetNestedChestCustodyState(
                actor, session, actor.SteamId,
                createForAcceptedWithdrawal: true);
            if (state == null) return;

            foreach (KeyValuePair<string, int> document in documents)
            {
                int old = state.AvailableDocuments.TryGetValue(
                    document.Key, out int count) ? count : 0;
                state.AvailableDocuments[document.Key] = checked(old + document.Value);
                state.TouchedDocuments.Add(document.Key);
                if (documentShellKeys.TryGetValue(
                        document.Key, out string shellKey))
                    state.DocumentShellKeys[document.Key] = shellKey;
            }
            foreach (KeyValuePair<string, int> shell in shells)
            {
                int old = state.AvailableShells.TryGetValue(
                    shell.Key, out int count) ? count : 0;
                state.AvailableShells[shell.Key] = checked(old + shell.Value);
                state.TouchedShells.Add(shell.Key);
            }
            var receipt = new NestedChestWithdrawalReceipt
            {
                OperationId = operationId,
                Actor = actor,
                Session = session,
                Root = root,
                RootJson = rootJson
            };
            foreach (KeyValuePair<string, int> document in documents)
                receipt.AvailableDocuments.Add(document.Key, document.Value);
            foreach (KeyValuePair<string, int> shell in shells)
                receipt.AvailableShells.Add(shell.Key, shell.Value);
            state.Withdrawals.Add(operationId, receipt);
            state.LastWithdrawalOperationId = operationId;
            BumpNestedChestCustodyMutationGeneration(state);
        }

        // The host's answer is this lease's to settle only when the lease was
        // captured in the same session and reset incarnation that registered the
        // move. Operation ids restart after a reset, so an id alone is not an
        // identity.
        private bool IsPendingChestMoveAnsweredBy(
            ChestMoveCapture pending,
            OperationV3Lease lease) =>
            pending != null && lease != null && lease.Session != null &&
            ReferenceEquals(
                pending.CaptureResetIncarnation, chestMoveCaptureResetIncarnation) &&
            pending.LocalAuthority != null &&
            ReferenceEquals(pending.LocalAuthority.Session, lease.Session);

        // A starter-container claim sends its request without moving anything
        // natively: nothing was captured after the move, so a rejection has no
        // optimistic delta to reverse.
        private static bool IsVacuousPendingChestMove(ChestMoveCapture pending) =>
            pending != null && !pending.NativeCallStarted &&
            pending.PlayerItemsAfter == null &&
            pending.PlayerEquippedItemsAfter == null;

        // Whether an earlier move on this chest is still awaiting the host's
        // verdict and so holds back a new one. The rule is the narrowest that
        // stays safe: only the same chest (a second move would carry the same
        // revision and token and be refused by the host as stale), only moves
        // of this session and reset incarnation whose request is out, only until
        // a verdict arrives, and only for ChestMoveVerdictWaitSeconds. Past the
        // bound the move stays registered, so a late verdict still settles it
        // exactly, but it no longer holds anything back: the host's stale
        // refusal of the next move carries the authoritative chest entry.
        internal bool TryFindChestMoveHoldingBack(
            ActorOperationSessionBinding session,
            long chestUniqueId,
            out ChestMoveCapture holder)
        {
            holder = null;
            if (session == null)
                return false;
            float now = Time.realtimeSinceStartup;
            foreach (ChestMoveCapture pending in pendingChestMoves.Values)
            {
                if (pending == null || pending.ChestUniqueId != chestUniqueId ||
                    pending.LocalAuthority == null ||
                    !ReferenceEquals(pending.LocalAuthority.Session, session) ||
                    !ReferenceEquals(
                        pending.CaptureResetIncarnation,
                        chestMoveCaptureResetIncarnation) ||
                    !pending.RequestMayHaveBeenSent || pending.RequestQuarantined ||
                    pending.VerdictReceived)
                    continue;

                if (now - pending.VerdictWaitStartedAt >= ChestMoveVerdictWaitSeconds)
                {
                    if (!pending.VerdictOverdueReported)
                    {
                        pending.VerdictOverdueReported = true;
                        CoopMod.Logger.LogWarning(
                            $"[InventorySync] Chest operation {pending.OperationId} " +
                            $"(chest {chestUniqueId}) has had no host verdict for " +
                            $"{ChestMoveVerdictWaitSeconds:0} s; later moves on this " +
                            "chest are no longer held back. Its optimistic delta " +
                            "stays until the host answers or the session resets " +
                            "(outcome unknown)");
                    }
                    continue;
                }

                holder = pending;
                return true;
            }
            return false;
        }

        /// <summary>What a reset or shutdown does with one pending chest move.</summary>
        internal enum ChestMoveResetAction : byte
        {
            /// <summary>Nothing left to settle.</summary>
            None = 0,

            /// <summary>
            /// A reversal started and did not finish: it is not replayed against
            /// a possibly changed target.
            /// </summary>
            LeaveUnfinishedReversal,

            /// <summary>The host accepted it: keep the delta and retire the move.</summary>
            KeepAcceptedDelta,

            /// <summary>The host rejected it and the delta is still applied: reverse it.</summary>
            ReverseRejectedDelta,

            /// <summary>
            /// No authenticated verdict ever arrived (for example a disconnect)
            /// and the request may have reached the host, so the outcome is
            /// unknown. Never lose items: an unanswered deposit is undone, so
            /// the item returns to the player; if the host had applied it, the
            /// item is now duplicated.
            /// </summary>
            ReverseUnknownDeposit,

            /// <summary>
            /// The same, for a withdrawal: it is kept and retired without
            /// reversing, so the item stays with the player; if the host had
            /// not applied it, the item is duplicated.
            /// </summary>
            KeepUnknownWithdrawal,

            /// <summary>
            /// The request never left this client, so the host cannot have
            /// applied the move: its delta is reversed in either direction,
            /// which loses nothing and duplicates nothing.
            /// </summary>
            ReverseNeverSent
        }

        // A reset follows the host's verdict where one is on record. A move that
        // never got one follows "never lose items" (product decision of
        // 2026-11-04): an unanswered deposit is undone and an unanswered
        // withdrawal is kept, so the rare failure is a duplicate, never a loss.
        // A pending move carries one direction (RequestedToChest is measured
        // from the chest's count change), so the rule applies per move.
        internal static ChestMoveResetAction ClassifyChestMoveForReset(
            ChestMoveCapture pending)
        {
            if (pending == null || pending.ResultRollbackApplied)
                return ChestMoveResetAction.None;
            if (pending.ResultRollbackStarted)
                return ChestMoveResetAction.LeaveUnfinishedReversal;
            if (pending.VerdictReceived)
                return pending.VerdictAccepted
                    ? ChestMoveResetAction.KeepAcceptedDelta
                    : ChestMoveResetAction.ReverseRejectedDelta;
            if (!pending.RequestMayHaveBeenSent)
                return ChestMoveResetAction.ReverseNeverSent;
            return pending.RequestedToChest
                ? ChestMoveResetAction.ReverseUnknownDeposit
                : ChestMoveResetAction.KeepUnknownWithdrawal;
        }

        private static string DescribePendingChestMove(ChestMoveCapture pending) =>
            $"operation {pending.OperationId} ('{pending.ItemId}' x{pending.RequestedCount} " +
            $"{(pending.RequestedToChest ? "deposit" : "withdrawal")}, chest " +
            $"{pending.ChestUniqueId}, request " +
            $"{(pending.RequestMayHaveBeenSent ? "sent" : "never sent")}" +
            $"{(pending.RequestQuarantined ? ", quarantined" : string.Empty)})";

        // A reset or shutdown follows the host's verdict where one is on record
        // (an accepted move keeps its delta, a rejected one is reversed). Only a
        // move that never got an authenticated verdict has an unknown outcome,
        // and it follows "never lose items": an unanswered deposit is undone (a
        // duplicate if the host had applied it) and an unanswered withdrawal is
        // kept and retired without reversing (a duplicate if the host had not
        // applied it). A move that was never sent cannot have been applied and
        // is reversed in either direction.
        private void RollBackPendingChestMoves(string reason)
        {
            if (pendingChestMoves.Count == 0)
                return;

            var pendingMoves = new List<ChestMoveCapture>(pendingChestMoves.Values);
            var settledOperations = new List<ChestMoveCapture>();
            int reversedUnknown = 0;
            int keptUnknown = 0;
            int reversedNeverSent = 0;
            int reversedRejected = 0;
            int keptAccepted = 0;
            int unfinished = 0;
            int notReversed = 0;
            for (int i = 0; i < pendingMoves.Count; i++)
            {
                ChestMoveCapture pending = pendingMoves[i];
                ChestMoveResetAction action = ClassifyChestMoveForReset(pending);
                if (action == ChestMoveResetAction.None)
                    continue;
                if (action == ChestMoveResetAction.LeaveUnfinishedReversal)
                {
                    if (pending.ResetFailureReported)
                        continue;
                    pending.ResetFailureReported = true;
                    unfinished++;
                    CoopMod.Logger.LogError(
                        $"[InventorySync] Left chest {DescribePendingChestMove(pending)} " +
                        $"during {reason}: a reversal of its personal delta started and " +
                        "did not finish, and it is not replayed; the personal inventory " +
                        "may still hold part of the move");
                    continue;
                }
                if (action == ChestMoveResetAction.KeepAcceptedDelta)
                {
                    keptAccepted++;
                    settledOperations.Add(pending);
                    CoopMod.Logger.LogInfo(
                        $"[InventorySync] Kept chest {DescribePendingChestMove(pending)} " +
                        $"during {reason}: the host had accepted it");
                    continue;
                }

                if (action == ChestMoveResetAction.KeepUnknownWithdrawal)
                {
                    keptUnknown++;
                    settledOperations.Add(pending);
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Kept chest {DescribePendingChestMove(pending)} " +
                        $"during {reason}: no host verdict ever arrived, so its outcome " +
                        "is unknown (never lose items: an unanswered withdrawal is kept " +
                        "and retired without reversing, so the item stays with the " +
                        "player; if the host had not applied it, the item is duplicated)");
                    continue;
                }

                string basis = action == ChestMoveResetAction.ReverseUnknownDeposit
                    ? "no host verdict ever arrived, so its outcome is unknown"
                    : action == ChestMoveResetAction.ReverseNeverSent
                        ? "its request was never sent, so the host cannot have applied it"
                        : "the host had rejected it";
                bool restored = RestorePersonalInventoryDelta(pending);
                if (restored)
                {
                    settledOperations.Add(pending);
                    if (action == ChestMoveResetAction.ReverseUnknownDeposit)
                    {
                        reversedUnknown++;
                        CoopMod.Logger.LogWarning(
                            $"[InventorySync] Reversed chest {DescribePendingChestMove(pending)} " +
                            $"during {reason}: {basis} (never lose items: an unanswered " +
                            "deposit is undone, so the item returns to the player; if " +
                            "the host had applied it, the item is duplicated)");
                    }
                    else
                    {
                        if (action == ChestMoveResetAction.ReverseNeverSent)
                            reversedNeverSent++;
                        else
                            reversedRejected++;
                        CoopMod.Logger.LogWarning(
                            $"[InventorySync] Reversed chest {DescribePendingChestMove(pending)} " +
                            $"during {reason}: {basis}");
                    }
                }
                else
                {
                    pending.ResetFailureReported = true;
                    notReversed++;
                    CoopMod.Logger.LogError(
                        $"[InventorySync] Could not reverse chest {DescribePendingChestMove(pending)} " +
                        $"during {reason}: {basis}; its optimistic personal delta " +
                        "stays applied");
                }
            }

            CoopMod.Logger.LogInfo(
                $"[InventorySync] Pending chest moves at {reason}: {reversedUnknown} " +
                $"unanswered deposits reversed, {keptUnknown} unanswered withdrawals " +
                $"kept, {reversedNeverSent} never sent and reversed, {reversedRejected} " +
                $"reversed after a host rejection, {keptAccepted} kept after a host " +
                $"acceptance, {unfinished} left with an unfinished reversal, " +
                $"{notReversed} that could not be reversed");

            for (int i = 0; i < settledOperations.Count; i++)
            {
                ChestMoveCapture settled = settledOperations[i];
                uint operationId = settled.OperationId;
                if (pendingChestMoves.TryGetValue(
                        operationId, out ChestMoveCapture currentPending) &&
                    ReferenceEquals(currentPending, settled))
                    pendingChestMoves.Remove(operationId);
            }
        }

        private bool BroadcastChestMoveResult(
            CSteamID target,
            uint operationId,
            bool accepted,
            uint revision,
            string reason,
            WorldGameObject chest,
            OperationV3Lease lease,
            Func<bool> targetCurrent = null,
            ChestResultTargetPin targetPin = null)
        {
            Item capturedData = chest?.data;
            List<Item> capturedInventory = capturedData?.inventory;
            List<Item> capturedSecondary = capturedData?.secondary_inventory;
            bool CapturedTargetCurrent() =>
                (chest == null ||
                 ReferenceEquals(chest.data, capturedData) &&
                 capturedData != null &&
                 ReferenceEquals(capturedData.inventory, capturedInventory) &&
                 ReferenceEquals(capturedData.secondary_inventory, capturedSecondary)) &&
                (targetCurrent == null || IsCurrentOrUnscoped(targetCurrent));
            if (!InventoryOperationV3Codec.EnsureFieldCoverage() ||
                !IsOperationV3LeaseCurrent(lease) ||
                !CapturedTargetCurrent())
                return false;

            return BroadcastChestMoveResultCore(
                target,
                operationId,
                accepted,
                revision,
                reason,
                chest,
                lease.Transport,
                lease.Session,
                () => IsOperationV3LeasePassiveCurrent(lease),
                () => IsOperationV3LeaseCurrent(lease),
                CapturedTargetCurrent,
                targetPin,
                lease.SenderContinuation);
        }

        private bool BroadcastChestMoveResult(
            CSteamID target,
            uint operationId,
            bool accepted,
            uint revision,
            string reason,
            WorldGameObject chest,
            LocalOperationInvocation invocation,
            Func<bool> targetCurrent,
            ChestResultTargetPin targetPin = null,
            CharacterHandleContinuation requesterContinuation = null)
        {
            if (invocation == null || invocation.Authority == null ||
                invocation.Authority.Session?.Role != ActorOperationSessionRole.Host ||
                !InventoryOperationV3Codec.EnsureFieldCoverage() ||
                !IsLocalOperationInvocationCurrent(invocation) ||
                targetCurrent != null && !IsCurrentOrUnscoped(targetCurrent))
                return false;

            bool CapturedTargetCurrent() =>
                IsLocalOperationInvocationPassiveCurrent(invocation) &&
                (targetPin == null ||
                 IsChestResultTargetPinCurrent(targetPin, resultHasEntry: false)) &&
                (targetCurrent == null || IsCurrentOrUnscoped(targetCurrent));
            Item capturedData = chest?.data;
            List<Item> capturedInventory = capturedData?.inventory;
            List<Item> capturedSecondary = capturedData?.secondary_inventory;
            bool ExactTargetCurrent() => CapturedTargetCurrent() &&
                (chest == null || ReferenceEquals(chest.data, capturedData) &&
                 capturedData != null &&
                 ReferenceEquals(capturedData.inventory, capturedInventory) &&
                 ReferenceEquals(capturedData.secondary_inventory, capturedSecondary));
            if (!ExactTargetCurrent())
                return false;

            InventoryWgoEntry entry = null;
            if (chest?.data != null)
            {
                // P1-02: no entry can be built for a withheld container. A refusal
                // goes out without one so the requester's move still ends; an
                // acceptance cannot be answered that way and is not sent.
                if (HasUnsupportedNestedSecondaryForCampaignWgo(
                        chest, ExactTargetCurrent))
                {
                    if (accepted) return false;
                }
                else
                {
                    entry = BuildCampaignOperationWgoEntry(chest, ExactTargetCurrent);
                    if (!ExactTargetCurrent()) return false;
                }
            }

            var result = new InventoryOperationV3Codec.ChestMoveResult
            {
                TargetSteamId = target.m_SteamID,
                OperationId = operationId,
                Accepted = accepted,
                Revision = revision,
                Reason = reason ?? string.Empty,
                HasEntry = entry != null
            };
            if (entry != null)
            {
                result.EntryUniqueId = entry.UniqueId;
                result.EntryObjId = entry.ObjId ?? string.Empty;
                result.EntryCustomTag = entry.CustomTag ?? string.Empty;
                result.EntryIsLocalPlayerInventory = entry.IsLocalPlayerInventory;
                result.EntryPosition = entry.Position;
                result.EntryItemJson = entry.ItemJson ?? string.Empty;
                result.EntrySecondaryItemJsons = entry.SecondaryItemJsons ??
                    new List<string>();
            }

            if (!InventoryOperationV3Codec.TryEncode(result, out byte[] payload) ||
                !ExactTargetCurrent() ||
                !IsLocalOperationInvocationCurrent(invocation))
                return false;
            SteamP2PManager transport = invocation.Authority.Transport;
            if (!TryCaptureChestResultDispatchProof(
                    payload, invocation.Authority.Session, target.m_SteamID,
                    operationId, revision, chest, targetPin,
                    invocation.Authority, requesterContinuation,
                    out Func<bool> dispatchCurrent) ||
                !ExactTargetCurrent() ||
                !IsLocalOperationInvocationCurrent(invocation))
                return false;
            return ReferenceEquals(SteamP2PManager.Instance, transport) &&
                transport.TryBroadcastInventorySyncGuarded(
                    payload,
                    invocation.Authority.Session,
                    ExactTargetCurrent,
                    dispatchCurrent);
        }

        private bool BroadcastChestMoveResult(
            CSteamID target,
            uint operationId,
            bool accepted,
            uint revision,
            string reason,
            WorldGameObject chest,
            LocalHostEgressScope scope,
            Func<bool> targetCurrent,
            ChestResultTargetPin targetPin = null)
        {
            if (scope == null ||
                !IsLocalHostEgressScopeCurrent(scope) ||
                targetCurrent != null && !IsCurrentOrUnscoped(targetCurrent))
                return false;

            bool ExactTargetCurrent() =>
                IsLocalHostEgressScopePassiveCurrent(scope) &&
                (targetPin == null ||
                 IsChestResultTargetPinCurrent(targetPin, resultHasEntry: false)) &&
                (targetCurrent == null || IsCurrentOrUnscoped(targetCurrent));
            Item capturedData = chest?.data;
            List<Item> capturedInventory = capturedData?.inventory;
            List<Item> capturedSecondary = capturedData?.secondary_inventory;
            bool TargetCurrent() => ExactTargetCurrent() &&
                (chest == null || ReferenceEquals(chest.data, capturedData) &&
                 capturedData != null &&
                 ReferenceEquals(capturedData.inventory, capturedInventory) &&
                 ReferenceEquals(capturedData.secondary_inventory, capturedSecondary));
            if (!TargetCurrent()) return false;

            InventoryWgoEntry entry = null;
            if (chest?.data != null)
            {
                // P1-02: see the invocation overload.
                if (HasUnsupportedNestedSecondaryForCampaignWgo(
                        chest, ExactTargetCurrent))
                {
                    if (accepted) return false;
                }
                else
                {
                    entry = BuildCampaignOperationWgoEntry(chest, TargetCurrent);
                    if (!TargetCurrent()) return false;
                }
            }

            var result = new InventoryOperationV3Codec.ChestMoveResult
            {
                TargetSteamId = target.m_SteamID,
                OperationId = operationId,
                Accepted = accepted,
                Revision = revision,
                Reason = reason ?? string.Empty,
                HasEntry = entry != null
            };
            if (entry != null)
            {
                result.EntryUniqueId = entry.UniqueId;
                result.EntryObjId = entry.ObjId ?? string.Empty;
                result.EntryCustomTag = entry.CustomTag ?? string.Empty;
                result.EntryIsLocalPlayerInventory = entry.IsLocalPlayerInventory;
                result.EntryPosition = entry.Position;
                result.EntryItemJson = entry.ItemJson ?? string.Empty;
                result.EntrySecondaryItemJsons = entry.SecondaryItemJsons ??
                    new List<string>();
            }

            if (!InventoryOperationV3Codec.TryEncode(result, out byte[] payload) ||
                !TargetCurrent() || !IsLocalHostEgressScopeCurrent(scope))
                return false;
            if (!TryCaptureChestResultDispatchProof(
                    payload, scope.Session, target.m_SteamID,
                    operationId, revision, chest, targetPin, null, null,
                    out Func<bool> dispatchCurrent) ||
                !TargetCurrent() || !IsLocalHostEgressScopeCurrent(scope))
                return false;
            return ReferenceEquals(SteamP2PManager.Instance, scope.Transport) &&
                scope.Transport.TryBroadcastInventorySyncGuarded(
                    payload,
                    scope.Session,
                    TargetCurrent,
                    dispatchCurrent);
        }

        private bool BroadcastChestMoveResultCore(
            CSteamID target,
            uint operationId,
            bool accepted,
            uint revision,
            string reason,
            WorldGameObject chest,
            SteamP2PManager transport,
            ActorOperationSessionBinding session,
            Func<bool> isPassiveCurrent,
            Func<bool> isCurrent,
            Func<bool> targetCurrent,
            ChestResultTargetPin targetPin = null,
            CharacterHandleContinuation requesterContinuation = null)
        {
            bool ExactTargetCurrent() => targetCurrent != null &&
                targetCurrent() &&
                (targetPin == null ||
                 IsChestResultTargetPinCurrent(targetPin, resultHasEntry: false));
            if (transport == null || !isCurrent() || !ExactTargetCurrent())
                return false;

            InventoryWgoEntry entry = null;
            if (chest?.data != null)
            {
                // P1-02: see the invocation overload.
                if (HasUnsupportedNestedSecondaryForCampaignWgo(
                        chest, ExactTargetCurrent))
                {
                    if (accepted) return false;
                }
                else
                {
                    entry = BuildCampaignOperationWgoEntry(
                        chest,
                        () => isPassiveCurrent() && ExactTargetCurrent());
                    if (!isPassiveCurrent() || !ExactTargetCurrent())
                        return false;
                }
            }

            var result = new InventoryOperationV3Codec.ChestMoveResult
            {
                TargetSteamId = target.m_SteamID,
                OperationId = operationId,
                Accepted = accepted,
                Revision = revision,
                Reason = reason ?? string.Empty,
                HasEntry = entry != null
            };
            if (entry != null)
            {
                result.EntryUniqueId = entry.UniqueId;
                result.EntryObjId = entry.ObjId ?? string.Empty;
                result.EntryCustomTag = entry.CustomTag ?? string.Empty;
                result.EntryIsLocalPlayerInventory = entry.IsLocalPlayerInventory;
                result.EntryPosition = entry.Position;
                result.EntryItemJson = entry.ItemJson ?? string.Empty;
                result.EntrySecondaryItemJsons = entry.SecondaryItemJsons ??
                    new List<string>();
            }

            if (!InventoryOperationV3Codec.TryEncode(result, out byte[] payload) ||
                !isPassiveCurrent() ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !isCurrent() || !isPassiveCurrent() || !ExactTargetCurrent())
                return false;
            if (!TryCaptureChestResultDispatchProof(
                    payload, session, target.m_SteamID, operationId, revision,
                    chest, targetPin, null, requesterContinuation,
                    out Func<bool> dispatchCurrent) ||
                !isPassiveCurrent() ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !isCurrent() || !ExactTargetCurrent())
                return false;
            bool AdmissionCurrent() => isPassiveCurrent() &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                isCurrent() && isPassiveCurrent() && ExactTargetCurrent();
            return transport.TryBroadcastInventorySyncGuarded(
                payload, session, AdmissionCurrent, dispatchCurrent);
        }

        internal void PublishAuthoritativeContainerState(
            WorldGameObject container,
            string source,
            OperationV3Lease operationLease = null,
            Func<bool> continuation = null,
            LocalOperationInvocation localInvocation = null) =>
            PublishAuthoritativeContainerStateCore(
                container, source, operationLease, continuation,
                localInvocation, null);

        private void PublishAuthoritativeContainerStateCore(
            WorldGameObject container,
            string source,
            OperationV3Lease operationLease,
            Func<bool> continuation,
            LocalOperationInvocation localInvocation,
            ChestResultTargetPin targetPin)
        {
            WorldGameObject exactContainer = container;
            Item exactData = exactContainer?.data;
            List<Item> exactInventory = exactData?.inventory;
            List<Item> exactSecondary = exactData?.secondary_inventory;
            long exactUniqueId = exactContainer?.unique_id ?? 0L;
            OnlineCoopManager entryOnline = OnlineCoopManager.Instance;
            LocalHostEgressScope localScope = null;
            bool EntryTargetCurrent() => exactContainer != null && exactData != null &&
                ReferenceEquals(container, exactContainer) &&
                ReferenceEquals(exactContainer.data, exactData) &&
                ReferenceEquals(exactData.inventory, exactInventory) &&
                ReferenceEquals(exactData.secondary_inventory, exactSecondary) &&
                exactContainer.unique_id == exactUniqueId &&
                ReferenceEquals(OnlineCoopManager.Instance, entryOnline);

            if (!EntryTargetCurrent())
                return;
            if (targetPin == null &&
                !TryCaptureChestResultTargetPin(
                    exactContainer, accepted: true, resultHasEntry: false,
                    out targetPin))
                return;
            if (!IsChestResultTargetPinCurrent(targetPin, resultHasEntry: false))
                return;
            if (operationLease == null && localInvocation == null &&
                !TryCaptureLocalHostEgressScope(out localScope))
                return;

            bool PassiveCurrent() => operationLease != null
                ? IsOperationV3LeasePassiveCurrent(operationLease)
                : localInvocation != null
                    ? IsLocalOperationInvocationPassiveCurrent(localInvocation)
                    : IsLocalHostEgressScopePassiveCurrent(localScope);
            bool Continued() => PassiveCurrent() &&
                EntryTargetCurrent() &&
                (continuation == null || IsCurrentOrUnscoped(continuation));
            OnlineCoopManager authorizedOnline = operationLease?.Online ??
                localInvocation?.Authority?.Online ?? localScope?.Online;

            try
            {
                if (!Continued() || container?.data == null ||
                    operationLease != null && !operationLease.LocalIsHost ||
                    !ReferenceEquals(authorizedOnline, entryOnline) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, authorizedOnline) ||
                    authorizedOnline?.IsOnlineCoopEnabled != true ||
                    !authorizedOnline.IsHost)
                    return;
                if (localInvocation != null &&
                    (localInvocation.Authority?.Session?.Role != ActorOperationSessionRole.Host ||
                     !ReferenceEquals(localInvocation.Authority.Transport,
                         SteamP2PManager.Instance)))
                    return;

                bool TargetCurrent() => Continued() &&
                    IsChestResultTargetPinCurrent(targetPin, resultHasEntry: false) &&
                    ReferenceEquals(container.data, exactData) &&
                    ReferenceEquals(exactData.inventory, exactInventory) &&
                    ReferenceEquals(exactData.secondary_inventory, exactSecondary) &&
                    container.unique_id == exactUniqueId;

                if (!TargetCurrent() || !ShouldSyncWgo(container, TargetCurrent))
                    return;
                // P1-02: a withheld container is not published: no revision
                // is spent and no entry is built for it.
                if (HasUnsupportedNestedSecondaryForCampaignWgo(
                        container, TargetCurrent))
                    return;
                if (!TargetCurrent() ||
                    (chestRevisions.TryGetValue(exactUniqueId, out uint currentRevision) &&
                     currentRevision == uint.MaxValue) ||
                    !TargetCurrent())
                    return;
                uint revision = IncrementChestRevision(exactUniqueId, TargetCurrent);
                if (revision == 0U || !TargetCurrent()) return;
                bool published;
                if (operationLease != null)
                {
                    published = BroadcastChestMoveResult(
                        CSteamID.Nil, 0U, true, revision, string.Empty,
                        container, operationLease, TargetCurrent, targetPin);
                }
                else if (localInvocation != null)
                {
                    published = BroadcastChestMoveResult(
                        CSteamID.Nil, 0U, true, revision, string.Empty,
                        container, localInvocation, TargetCurrent, targetPin);
                }
                else
                {
                    published = BroadcastChestMoveResult(
                        CSteamID.Nil, 0U, true, revision, string.Empty,
                        container, localScope, TargetCurrent, targetPin);
                }
                if (!published || !TargetCurrent()) return;
                QueueOpenChestRedraw(exactUniqueId, TargetCurrent);
                if (!TargetCurrent()) return;
                CoopMod.Logger.LogInfo(
                    $"[InventorySync] Published canonical container state for " +
                    $"{source} uid={exactUniqueId} revision={revision}");
                TargetCurrent();
            }
            catch (Exception ex)
            {
                if (PassiveCurrent())
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Could not publish canonical container state " +
                        $"for {source}: {ex.Message}");
            }
            finally
            {
                if (localScope != null)
                    EndLocalHostEgressScope(localScope);
            }
        }
    }
}
