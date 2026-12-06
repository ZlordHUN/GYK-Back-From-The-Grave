using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using InventorySnapshot = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.Snapshot;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;
using InventoryDropEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.DropEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Synchronizes shared live item economy state that is not covered by the initial host save:
    /// container inventories, nested item params, and world drops. Player inventories and
    /// equipped toolbar slots are deliberately private to each player; a sender-keyed
    /// inventory baseline is retained by the host only to validate personal item use.
    /// Clients send only changes relative to the last host baseline; the host applies them
    /// and rebroadcasts a canonical full snapshot.
    /// </summary>
    public partial class InventorySync : MonoBehaviour
    {
        private const byte PayloadVersion = 2;
        private const float SyncIntervalSeconds = 3f;
        private const int MaxPayloadBytes = 1024 * 1024;
        private const int MaxWgoEntries = 4096;
        private const int MaxDropEntries = 4096;
        private const int MaxToolbarSlots = 16;
        private const double CaptureWarningMilliseconds = 20.0;
        private const int MaxDiagnosticDirtyEntries = 6;
        private const int MaxDiagnosticExcerptCharacters = 96;

        private static InventorySync _instance;
        public static InventorySync Instance => _instance;

        private readonly Dictionary<ulong, uint> lastReceivedSequenceByOrigin = new Dictionary<ulong, uint>();
        private readonly HashSet<string> locallyMutatedWgoKeys = new HashSet<string>();
        private readonly Dictionary<string, ulong> locallyMutatedWgoKeyGenerations =
            new Dictionary<string, ulong>();
        private ulong nextLocalMutationGeneration;
        private readonly HashSet<ulong> reportedRejectedClientDropPeers =
            new HashSet<ulong>();

        private bool isSyncEnabled;
        private object receiverSubscriptionCycle;
        private SteamP2PManager receiverSubscriptionTransport;

        /// <summary>Subscription readiness only; does not certify an applied baseline.</summary>
        public bool IsStateReceiverReady => isSyncEnabled && isActiveAndEnabled &&
            receiverSubscriptionTransport != null &&
            ReferenceEquals(receiverSubscriptionTransport, SteamP2PManager.Instance);
        private bool hasHostBaseline;
        private bool isApplyingRemote;
        private float lastSendTime = -SyncIntervalSeconds;
        private uint nextSequence;
        private string lastSentFingerprint = string.Empty;
        private string hostBaselineDropsFingerprint = string.Empty;
        private float lastImmediateSendTime;
        private bool hasPendingImmediateSend;
        private float nextCaptureFailureLogAt;

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            AffectedWindows = this;
            DontDestroyOnLoad(gameObject);
            CoopMod.Logger.LogInfo("[InventorySync] Initialized");
        }

        private void OnEnable()
        {
            object cycle = new object();
            receiverSubscriptionCycle = cycle;
            receiverSubscriptionTransport = null;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnInventorySyncReceived -= OnInventorySyncReceived;
                SteamP2PManager.Instance.OnInventorySyncReceived += OnInventorySyncReceived;
            }
            if (ReferenceEquals(receiverSubscriptionCycle, cycle) && isActiveAndEnabled &&
                transport != null && ReferenceEquals(SteamP2PManager.Instance, transport))
                receiverSubscriptionTransport = transport;
            CombatSync.BindLocalBagAcquisitionRecorder(TryRecordLocalBagAcquisition);
        }

        private void OnDisable()
        {
            CombatSync.UnbindLocalBagAcquisitionRecorder(this);
            receiverSubscriptionCycle = null;
            receiverSubscriptionTransport = null;
            try
            {
                if (SteamP2PManager.Instance != null)
                    SteamP2PManager.Instance.OnInventorySyncReceived -= OnInventorySyncReceived;
            }
            finally
            {
                receiverSubscriptionCycle = null;
                receiverSubscriptionTransport = null;
            }
        }

        public void EnableSync()
        {
            RollBackPendingChestMoves("inventory sync reset");
            ChestHoldEnabled();
            PersonalHoldEnabled();
            isSyncEnabled = true;
            hasHostBaseline = false;
            ResetRemoteApplyScope();
            ResetInventoryOperationV3Incarnation();
            ResetFloorChestState();
            ResetSnapshotSendState();
            lastSendTime = -SyncIntervalSeconds;
            suppressSendUntil = 0f;
            ResetOutgoingSnapshotSequenceForEnableSync();
            receiverBaselineLifetime = null;
            hostAcceptedDropCustody = null;
            lastSentFingerprint = string.Empty;
            hostBaselineWgoFingerprints.Clear();
            locallyMutatedWgoKeys.Clear();
            locallyMutatedWgoKeyGenerations.Clear();
            chestRevisions.Clear();
            processedChestOperations.Clear();
            // While the game keeps running, a reset freezes every live member's
            // departure custody into the store; otherwise it clears the custody.
            DepartureCustodyRuntime.ResetSession();
            remotePersonalInventoryCheckpoints.Clear();
            localNestedWithdrawalReceipts.Clear();
            nestedChestCustodyByActor.Clear();
            localBagAcquisitionWitnesses.Clear();
            personalInventoryCheckpointInFlightBagAcquisitions.Clear();
            personalUseReservations.Clear();
            personalUseDecisionReceipts.Clear();
            reportedRejectedClientDropPeers.Clear();
            reportedCharacterHandleFailures.Clear();
            RejectedInventoryTargetDiagnostics.Clear();
            ItemOwnerCache.Clear();
            hostBaselineDropsFingerprint = string.Empty;
            lastImmediateSendTime = 0f;
            hasPendingImmediateSend = false;
            nextCaptureFailureLogAt = 0f;
            lastReceivedSequenceByOrigin.Clear();
            ClearSnapshotReceiveSequenceWindows();
            nextChestOperationId = 0;
            chestMoveCaptureDepth = 0;
            nextPersonalUseOperationId = 0;
            personalUseOperationIdExhaustionReported = false;
            pendingPersonalUse = null;
            personalInventoryActor = null;
            approvedPersonalUseToken = null;
            lastAcknowledgedPersonalInventoryRevision = 0U;
            personalInventoryCheckpointInFlightRevision = 0U;
            ResetPersonalInventoryCheckpointDirty(true);
            personalInventorySchemaRefusalReported = false;
            personalInventoryCheckpointInFlightPayload = null;
            personalInventoryLastAcknowledgedPayload = null;
            personalInventoryCheckpointInFlightPrimaryRoots = null;
            personalInventoryCheckpointInFlightSecondaryRoots = null;
            personalInventoryLastAcknowledgedPrimaryRoots = null;
            personalInventoryLastAcknowledgedSecondaryRoots = null;
            personalInventoryLastAcknowledgedSession = null;
            personalInventoryLastAcknowledgedActor = null;
            personalInventoryLastAcknowledgedRootsRevision = 0U;
            personalInventoryCheckpointSentAt = 0f;
            personalInventoryCheckpointRetryCount = 0;
            personalInventoryCheckpointRetryExhausted = false;
            affectedViews.Clear();

            TryCaptureLocalCharacterContinuation(
                "inventory sync enable",
                out personalInventoryActor);

            CoopMod.Logger.LogInfo("[InventorySync] Sync enabled");

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop != null && onlineCoop.IsOnlineCoopEnabled && onlineCoop.IsHost)
            {
                SendLocalSnapshot(force: true);
            }
        }

        public void DisableSync()
        {
            isSyncEnabled = false;
            receiverBaselineLifetime = null;
            hostAcceptedDropCustody = null;
            ResetRemoteApplyScope();
            ResetInventoryOperationV3Incarnation();
            ResetFloorChestState();
            RollBackPendingChestMoves("inventory sync shutdown");
            ChestHoldDisabled();
            PersonalHoldDisabled();
            lastReceivedSequenceByOrigin.Clear();
            ClearSnapshotReceiveSequenceWindows();
            hostBaselineWgoFingerprints.Clear();
            locallyMutatedWgoKeys.Clear();
            locallyMutatedWgoKeyGenerations.Clear();
            chestRevisions.Clear();
            processedChestOperations.Clear();
            // While the game keeps running, a reset freezes every live member's
            // departure custody into the store; otherwise it clears the custody.
            DepartureCustodyRuntime.ResetSession();
            remotePersonalInventoryCheckpoints.Clear();
            localNestedWithdrawalReceipts.Clear();
            nestedChestCustodyByActor.Clear();
            localBagAcquisitionWitnesses.Clear();
            personalInventoryCheckpointInFlightBagAcquisitions.Clear();
            personalUseReservations.Clear();
            personalUseDecisionReceipts.Clear();
            reportedRejectedClientDropPeers.Clear();
            reportedCharacterHandleFailures.Clear();
            RejectedInventoryTargetDiagnostics.Clear();
            ItemOwnerCache.Clear();
            chestMoveCaptureDepth = 0;
            personalUseOperationIdExhaustionReported = false;
            pendingPersonalUse = null;
            personalInventoryActor = null;
            approvedPersonalUseToken = null;
            lastAcknowledgedPersonalInventoryRevision = 0U;
            personalInventoryCheckpointInFlightRevision = 0U;
            ResetPersonalInventoryCheckpointDirty(false);
            personalInventorySchemaRefusalReported = false;
            personalInventoryCheckpointInFlightPayload = null;
            personalInventoryLastAcknowledgedPayload = null;
            personalInventoryCheckpointInFlightPrimaryRoots = null;
            personalInventoryCheckpointInFlightSecondaryRoots = null;
            personalInventoryLastAcknowledgedPrimaryRoots = null;
            personalInventoryLastAcknowledgedSecondaryRoots = null;
            personalInventoryLastAcknowledgedSession = null;
            personalInventoryLastAcknowledgedActor = null;
            personalInventoryLastAcknowledgedRootsRevision = 0U;
            personalInventoryCheckpointSentAt = 0f;
            personalInventoryCheckpointRetryCount = 0;
            personalInventoryCheckpointRetryExhausted = false;
            hasPendingImmediateSend = false;
            ResetSnapshotSendState();
            affectedViews.Clear();
            CoopMod.Logger.LogInfo("[InventorySync] Sync disabled");
        }

        internal static bool IsApplyingRemote => Instance != null && Instance.isApplyingRemote;
        internal static bool IsSuppressingMutationCapture =>
            CraftSync.IsApplyingAutopsyExtraction ||
            (Instance != null && (Instance.isApplyingRemote || Instance.chestMoveCaptureDepth > 0));

        private bool TryCaptureLocalCharacterContinuation(
            string boundary,
            out CharacterHandleContinuation continuation)
        {
            continuation = null;
            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure resolveFailure))
            {
                ReportCharacterHandleFailure(boundary, resolveFailure);
                return false;
            }
            if (!SteamIdCharacterResolver.TryCapture(
                    handle,
                    out continuation,
                    out CharacterHandleFailure captureFailure))
            {
                ReportCharacterHandleFailure(boundary, captureFailure);
                return false;
            }

            return true;
        }

        private bool TryEnterPendingPersonalUseActor(
            PendingPersonalUse pending,
            string boundary,
            out CharacterActorScope actorScope,
            out SteamIdCharacterHandle handle,
            out WorldGameObject player)
        {
            actorScope = null;
            handle = null;
            player = null;
            if (pending?.Actor == null)
            {
                ReportCharacterHandleFailure(
                    boundary,
                    CharacterHandleFailure.InvalidHandle);
                return false;
            }
            if (!pending.Actor.TryEnter(
                    out actorScope,
                    out CharacterHandleFailure resumeFailure))
            {
                ReportCharacterHandleFailure(boundary, resumeFailure);
                return false;
            }
            handle = actorScope.Handle;
            if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out player,
                    out CharacterHandleFailure liveFailure))
            {
                actorScope.Dispose();
                actorScope = null;
                handle = null;
                ReportCharacterHandleFailure(boundary, liveFailure);
                return false;
            }

            return true;
        }

        private static bool IsCurrentActorBinding(
            CharacterHandleContinuation continuation,
            SteamIdCharacterHandle expectedActor)
        {
            return continuation != null && expectedActor != null &&
                   SteamIdCharacterResolver.TryResume(
                       continuation,
                       out SteamIdCharacterHandle resolved,
                       out CharacterHandleFailure _) &&
                   object.ReferenceEquals(resolved, expectedActor);
        }

        private static bool TryCaptureCharacterItemPath(
            Item root,
            Item target,
            out CharacterItemPath path)
        {
            path = null;
            if (root == null || target == null)
                return false;

            var segments = new List<CharacterItemPathSegment>();
            if (!TryFindCharacterItemPath(
                    root,
                    target,
                    0,
                    segments))
            {
                return false;
            }

            path = new CharacterItemPath
            {
                Segments = segments.ToArray()
            };
            return true;
        }

        private static bool TryFindCharacterItemPath(
            Item current,
            Item target,
            int depth,
            List<CharacterItemPathSegment> segments)
        {
            if (current == null || target == null)
                return false;
            if (object.ReferenceEquals(current, target))
                return true;
            if (depth >= MaxPersonalItemPathDepth)
                return false;

            if (TryFindCharacterItemPathInList(
                    current.inventory,
                    target,
                    depth,
                    secondary: false,
                    segments))
            {
                return true;
            }
            return TryFindCharacterItemPathInList(
                current.secondary_inventory,
                target,
                depth,
                secondary: true,
                segments);
        }

        private static bool TryFindCharacterItemPathInList(
            List<Item> items,
            Item target,
            int depth,
            bool secondary,
            List<CharacterItemPathSegment> segments)
        {
            if (items == null)
                return false;

            for (int i = 0; i < items.Count; i++)
            {
                segments.Add(new CharacterItemPathSegment
                {
                    Secondary = secondary,
                    Index = i
                });
                if (TryFindCharacterItemPath(
                        items[i],
                        target,
                        depth + 1,
                        segments))
                {
                    return true;
                }
                segments.RemoveAt(segments.Count - 1);
            }

            return false;
        }

        private static bool TryResolveCharacterItemPath(
            Item root,
            CharacterItemPath path,
            out Item item)
        {
            item = root;
            if (root == null || path?.Segments == null ||
                path.Segments.Length > MaxPersonalItemPathDepth)
            {
                item = null;
                return false;
            }

            for (int i = 0; i < path.Segments.Length; i++)
            {
                CharacterItemPathSegment segment = path.Segments[i];
                List<Item> items = segment.Secondary
                    ? item?.secondary_inventory
                    : item?.inventory;
                if (items == null || segment.Index < 0 ||
                    segment.Index >= items.Count)
                {
                    item = null;
                    return false;
                }
                item = items[segment.Index];
                if (item == null)
                    return false;
            }

            return item != null;
        }

        private static bool TryResolvePendingPersonalItem(
            PendingPersonalUse pending,
            WorldGameObject player,
            out Item item,
            out Item useFromBag)
        {
            item = null;
            useFromBag = null;
            Item root = player?.data;
            if (pending == null || root == null ||
                !TryResolveCharacterItemPath(
                    root,
                    pending.ItemPath,
                    out item) ||
                item.IsEmpty() ||
                !string.Equals(
                    item.id,
                    pending.ItemId,
                    StringComparison.Ordinal) ||
                item.definition?.can_be_used != true)
            {
                item = null;
                return false;
            }

            if (pending.UseFromBagPath == null)
                return true;
            if (!TryResolveCharacterItemPath(
                    root,
                    pending.UseFromBagPath,
                    out useFromBag) ||
                !ContainsItemReference(useFromBag, item, 0))
            {
                item = null;
                useFromBag = null;
                return false;
            }

            return true;
        }

        internal void OnPeerLeftLobby(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return;

            FloorChestPeerLeft(peer.m_SteamID);
            ChestMovesReleasedFor(peer.m_SteamID);
            PersonalUseReleasedFor(peer.m_SteamID);
            remotePersonalInventoryCheckpoints.Remove(peer.m_SteamID);
            nestedChestCustodyByActor.Remove(peer.m_SteamID);
            personalUseReservations.Remove(peer.m_SteamID);
            RemovePersonalUseDecisionReceipts(peer.m_SteamID);
            reportedRejectedClientDropPeers.Remove(peer.m_SteamID);
            // A released origin restarts its snapshot sequence at one. Both
            // per-origin fences would otherwise drop its next membership's
            // snapshots until the new counter passed the old mark.
            lastReceivedSequenceByOrigin.Remove(peer.m_SteamID);
            snapshotReceiveLane.Forget(peer.m_SteamID);
            PendingPersonalUse pending = pendingPersonalUse;
            if (pending != null && pending.HostSteamId == peer.m_SteamID)
            {
                ClearPendingPersonalUse(
                    pending,
                    "authoritative host left the session");
            }
            if (processedChestOperations.Count == 0)
                return;

            string prefix = peer.m_SteamID + ":";
            var stale = new List<string>();
            foreach (string operation in processedChestOperations)
            {
                if (operation.StartsWith(prefix, StringComparison.Ordinal) &&
                    !uncertainChestOperations.Contains(operation))
                    stale.Add(operation);
            }
            for (int i = 0; i < stale.Count; i++)
                processedChestOperations.Remove(stale[i]);
        }

        private bool HasPendingExplicitLocalChanges()
        {
            // Explicit mutation keys represent changes that have not reached the
            // host yet. Re-capturing every inventory and comparing it with the old
            // baseline here also classifies the host's incoming canonical delta as
            // a new local edit. During autopsy that produced a reliable echo loop:
            // client re-sent the corpse table, host echoed it, and the client sent
            // it again roughly every 150 ms. Once an explicit delta has been sent,
            // accept the host echo and advance the baseline.
            RetirePendingHostOwnedOrdinaryChestDirtyKeys();
            return locallyMutatedWgoKeys.Count > 0 || hasPendingImmediateSend;
        }

        // True only on a joining player whose keeper is held for the starting
        // world data: control is off and the loading screen is up, so nothing
        // on this copy can have been changed by that player.
        private bool IsLocalKeeperHeldForStartingWorld()
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            return online != null && online.IsOnlineCoopEnabled && !online.IsHost &&
                GameLoadSync.Instance?.IsHoldingForStateBaselines == true;
        }

        // A container change the game made on this copy while the keeper was
        // held can never reach the host first: a client sends nothing before
        // its first host baseline. The host's baseline replaces every campaign
        // container, so the change is dropped rather than left to hold that
        // baseline off. The player's own inventory is never in this set.
        private void DropHeldKeeperLocalChanges()
        {
            int count = locallyMutatedWgoKeys.Count;
            var shown = new List<string>();
            foreach (string key in locallyMutatedWgoKeys)
            {
                if (shown.Count >= 3) break;
                shown.Add(key);
            }
            bool hadSend = hasPendingImmediateSend;
            locallyMutatedWgoKeys.Clear();
            locallyMutatedWgoKeyGenerations.Clear();
            pendingSnapshotSendTicket = null;
            hasPendingImmediateSend = false;
            CoopMod.Logger.LogInfo(
                "[InventorySync] Dropped " + count + " container change(s)" +
                (hadSend ? " and a waiting send" : string.Empty) +
                " the game made here while this player was held for the starting world data " +
                "[" + string.Join(", ", shown.ToArray()) + "]; the host's inventory baseline replaces them.");
        }

        private string lastInventoryBaselineDeferral;
        private float nextInventoryBaselineDeferralLogAt;

        // Logs why a host inventory baseline was put off: on each new reason or
        // offer, otherwise at most every 10 s. Without it a stalled join showed
        // nothing on the joining player's side.
        private void NoteInventoryBaselineDeferred(ulong sequence, string reason)
        {
            string text = "offer " + sequence + ": " + (reason ?? "no reason");
            float now = Time.realtimeSinceStartup;
            if (string.Equals(text, lastInventoryBaselineDeferral, StringComparison.Ordinal) &&
                now < nextInventoryBaselineDeferralLogAt)
                return;
            lastInventoryBaselineDeferral = text;
            nextInventoryBaselineDeferralLogAt = now + 10f;
            CoopMod.Logger.LogInfo("[InventorySync] Host inventory baseline put off, " + text);
        }

        private void NoteInventoryBaselineApplied(ulong sequence, int offered, int notOfferedHere)
        {
            lastInventoryBaselineDeferral = null;
            CoopMod.Logger.LogInfo("[InventorySync] Host inventory baseline applied, offer " + sequence +
                ": " + offered + " container(s) written; " + notOfferedHere +
                " active here but not in the offer keep what this game loaded.");
        }

        private bool IsStaleSnapshot(InventorySnapshot snapshot)
        {
            if (snapshot == null || snapshot.Sequence == 0U)
                return true;

            uint lastSequence;
            if (lastReceivedSequenceByOrigin.TryGetValue(snapshot.OriginSteamId, out lastSequence) &&
                snapshot.Sequence <= lastSequence)
            {
                return true;
            }

            return false;
        }

        private bool ApplySnapshot(
            InventorySnapshot snapshot,
            PreparedSnapshotItems prepared,
            SnapshotReceiveLease receiveLease,
            bool requireExactWgoRows = false)
            => ApplySnapshotCore(
                snapshot, prepared, receiveLease, requireExactWgoRows);

        private void ApplySnapshotToBaseline(InventorySnapshot snapshot)
        {
            if (snapshot.IsFull)
            {
                hostBaselineWgoFingerprints.Clear();
            }

            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
            {
                InventoryWgoEntry entry = snapshot.WgoEntries[i];
                hostBaselineWgoFingerprints[entry.Key] = entry.Fingerprint;
            }

            if (snapshot.IsFull || snapshot.HasDrops)
            {
                hostBaselineDropsFingerprint = snapshot.DropsFingerprint;
            }

            hasHostBaseline = true;
        }

        private static bool CanUseInventoryState()
        {
            if (!MainGame.game_started || MainGame.me?.save == null ||
                MainGame.me.world_root == null)
            {
                return false;
            }

            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online?.IsOnlineCoopEnabled == true)
            {
                return SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle _,
                    out WorldGameObject _,
                    out CharacterHandleFailure _);
            }

            return MainGame.me.player != null;
        }

        private static bool IsExpectedHost(CSteamID senderID)
        {
            var lobbyID = SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobbyID == CSteamID.Nil)
                return true;

            return SteamMatchmaking.GetLobbyOwner(lobbyID) == senderID;
        }

        private static void LogSnapshotDiagnostics(
            InventorySnapshot snapshot,
            bool isHost,
            bool force,
            int payloadBytes,
            double captureMilliseconds,
            long serializationTicks,
            long sendTicks)
        {
            string details = snapshot.DiagnosticDirtyEntries != null &&
                             snapshot.DiagnosticDirtyEntries.Count > 0
                ? string.Join(" || ", snapshot.DiagnosticDirtyEntries.ToArray())
                : "none";
            string drops = string.IsNullOrEmpty(snapshot.DiagnosticDropsChange)
                ? "unchanged"
                : snapshot.DiagnosticDropsChange;

            CoopMod.Logger.LogWarning(
                $"[PERF][InventorySync] role={(isHost ? "host" : "client")} " +
                $"sequence={snapshot.Sequence} force={force} full={snapshot.IsFull} " +
                $"eligible_wgos={snapshot.DiagnosticEligibleWgoCount} " +
                $"sent_wgos={snapshot.WgoEntries.Count} drops={snapshot.Drops.Count} " +
                $"payload={payloadBytes}B capture={captureMilliseconds:F1}ms " +
                $"serialize={TicksToMilliseconds(serializationTicks):F1}ms " +
                $"send={TicksToMilliseconds(sendTicks):F1}ms " +
                $"reasons=full:{snapshot.DiagnosticFullEntryCount}," +
                $"explicit:{snapshot.DiagnosticExplicitDirtyCount}," +
                $"missing:{snapshot.DiagnosticMissingBaselineCount}," +
                $"fingerprint:{snapshot.DiagnosticFingerprintChangedCount} " +
                $"dirty=[{details}] drops_change=[{drops}]");
        }

        private static string DescribeWgoDiagnostic(
            WgoCheapFingerprint entry,
            string reason,
            string baselineFingerprint)
        {
            string objId = entry.Wgo?.obj_id ?? string.Empty;
            return $"reason={reason} key='{ClipDiagnostic(entry.Key, 80)}' " +
                   $"obj='{ClipDiagnostic(objId, 48)}' " +
                   DescribeFingerprintDifference(
                       baselineFingerprint,
                       entry.Fingerprint);
        }

        private static string DescribeFingerprintDifference(
            string baseline,
            string current)
        {
            baseline = baseline ?? string.Empty;
            current = current ?? string.Empty;
            if (string.Equals(baseline, current, StringComparison.Ordinal))
            {
                return $"fingerprint_unchanged len={current.Length}";
            }

            int commonLength = Math.Min(baseline.Length, current.Length);
            int differenceIndex = 0;
            while (differenceIndex < commonLength &&
                   baseline[differenceIndex] == current[differenceIndex])
            {
                differenceIndex++;
            }

            int excerptStart = Math.Max(0, differenceIndex - 24);
            return $"diff_at={differenceIndex} old_len={baseline.Length} " +
                   $"new_len={current.Length} " +
                   $"old='{FingerprintExcerpt(baseline, excerptStart)}' " +
                   $"new='{FingerprintExcerpt(current, excerptStart)}'";
        }

        private static string FingerprintExcerpt(string value, int start)
        {
            if (string.IsNullOrEmpty(value) || start >= value.Length)
                return string.Empty;

            int length = Math.Min(
                MaxDiagnosticExcerptCharacters,
                value.Length - start);
            return EscapeDiagnostic(value.Substring(start, length));
        }

        private static string ClipDiagnostic(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;
            string escaped = EscapeDiagnostic(value);
            return escaped.Length <= maxLength
                ? escaped
                : escaped.Substring(0, maxLength) + "...";
        }

        private static string EscapeDiagnostic(string value)
        {
            return (value ?? string.Empty)
                .Replace("\\", "\\\\")
                .Replace("'", "\\'")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n")
                .Replace("\t", "\\t");
        }

        private static double TicksToMilliseconds(long ticks)
        {
            return ticks * 1000.0 / Stopwatch.Frequency;
        }

        private static List<InventoryWgoEntry> CaptureWgoEntries()
        {
            var entries = new List<InventoryWgoEntry>();
            List<WorldGameObject> worldObjects = MainGame.me.GetListOfWorldObjects();
            if (worldObjects == null)
                return entries;

            for (int i = 0; i < worldObjects.Count; i++)
            {
                WorldGameObject wgo = worldObjects[i];
                if (!ShouldSyncWgo(wgo))
                    continue;

                InventoryWgoEntry entry = BuildWgoEntry(wgo);
                if (!string.IsNullOrEmpty(entry.Key))
                {
                    entries.Add(entry);
                }
            }

            entries.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            return entries;
        }

        internal static void InvalidateEligibleWgoCache()
        {
            EligibleWgoCache.Clear();
            ItemOwnerCache.Clear();
            _eligibleWgoCacheBuildTime = -1000f;
        }

        /// <summary>
        /// Key to fingerprint map of every eligible campaign WGO, built from the
        /// cheap fingerprint (BuildCheapItemFingerprint) without invoking JSON.
        /// That fingerprint is capture-local change detection and is never
        /// serialized. It covers the container's inventory_size and both of its
        /// item lists; for each item up to four levels below the container and
        /// 8192 nodes in all, the id, value, durability, hp, progress, money,
        /// inventory_size, generation metadata (linked_id, chance_group,
        /// is_unique, equipped_as, worker_unique_id, drop_zone_id, sub_name,
        /// multiquality_items and the four SmartExpressions), every other
        /// nonzero _params atom by name, and the item's own inventory and
        /// secondary_inventory. Item order is part of it, parameter insertion
        /// order is not. It does not cover the container's own id, scalars or
        /// _params, and past a bound it records only list counts and a marker.
        /// </summary>
        private static Dictionary<string, string> BuildCurrentWgoFingerprintMap()
        {
            // Reuse the cheap fingerprint path so ApplySnapshot does NOT re-serialize
            // every WGO inventory to JSON just to decide which entries to apply.
            var result = new Dictionary<string, string>();
            List<WgoCheapFingerprint> entries = CaptureCheapWgoFingerprints();
            for (int i = 0; i < entries.Count; i++)
            {
                WgoCheapFingerprint entry = entries[i];
                result[entry.Key] = entry.Fingerprint;
            }

            return result;
        }

        internal static WorldGameObject FindWgoByData(Item data)
        {
            if (data == null)
                return null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online?.IsOnlineCoopEnabled == true)
            {
                if (SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                        out SteamIdCharacterHandle _,
                        out WorldGameObject localPlayer,
                        out CharacterHandleFailure _) &&
                    object.ReferenceEquals(localPlayer.data, data))
                {
                    return localPlayer;
                }
            }
            else if (MainGame.me?.player != null &&
                     object.ReferenceEquals(MainGame.me.player.data, data))
            {
                return MainGame.me.player;
            }
            if (ItemOwnerCache.TryGetValue(data, out WorldGameObject cachedOwner) &&
                cachedOwner != null &&
                !cachedOwner.is_removed &&
                ContainsItemReference(cachedOwner.data, data, 0))
            {
                return cachedOwner;
            }
            ItemOwnerCache.Remove(data);

            List<WorldGameObject> worldObjects = WGORegistry.Instance?.SnapshotAll() ?? MainGame.me?.GetListOfWorldObjects();
            if (worldObjects == null)
                return null;

            for (int i = 0; i < worldObjects.Count; i++)
            {
                WorldGameObject wgo = worldObjects[i];
                if (wgo != null && ContainsItemReference(wgo.data, data, 0))
                {
                    ItemOwnerCache[data] = wgo;
                    return wgo;
                }
            }

            return null;
        }

        private static bool ContainsItemReference(
            Item root,
            Item target,
            int depth)
        {
            if (root == null || target == null || depth > 4)
                return false;
            if (object.ReferenceEquals(root, target))
                return true;

            if (ContainsItemReference(root.inventory, target, depth + 1))
                return true;
            return ContainsItemReference(
                root.secondary_inventory,
                target,
                depth + 1);
        }

        private static bool ContainsItemReference(
            List<Item> items,
            Item target,
            int depth)
        {
            if (items == null)
                return false;

            for (int i = 0; i < items.Count; i++)
            {
                if (ContainsItemReference(items[i], target, depth))
                    return true;
            }

            return false;
        }

        private bool ApplyDrops(
            List<InventoryDropEntry> drops,
            IList<Item> decodedItems,
            InventorySnapshot snapshot,
            SnapshotReceiveLease receiveLease)
        {
            DropsList list = receiveLease?.DropList;
            List<DropResGameObject> dropsList = receiveLease?.DropObjects;
            bool IsDropOperationCurrent() =>
                IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) &&
                IsSnapshotCampaignHeadCurrent(receiveLease);
            bool IsDropListCurrent() =>
                IsDropOperationCurrent() &&
                IsSnapshotReceiveOperationPassiveCurrent(snapshot, receiveLease) &&
                ReferenceEquals(DropsList.me, list) &&
                dropsList != null && ReferenceEquals(list?.drops, dropsList);
            bool IsDropMutationCurrent(
                DropResGameObject drop,
                Item item,
                GameObject gameObject) =>
                IsDropOperationCurrent() &&
                IsSnapshotReceiveOperationPassiveCurrent(snapshot, receiveLease) &&
                IsExactDropCurrent(list, dropsList, drop, item, gameObject);
            if (list == null || decodedItems == null ||
                !IsDropListCurrent())
                return false;

            CombatSync.PushDropCreateSuppression();
            try
            {
                var existingDrops = new List<DropResGameObject>(dropsList);
                var matchedDrops = new HashSet<DropResGameObject>();

                if (drops != null)
                {
                    for (int i = 0; i < drops.Count; i++)
                    {
                        if (!IsSnapshotReceiveOperationPassiveCurrent(snapshot, receiveLease) ||
                            !ReferenceEquals(DropsList.me, list) ||
                            !ReferenceEquals(list.drops, dropsList) ||
                            i >= decodedItems.Count)
                            return false;
                        InventoryDropEntry entry = drops[i];
                        if (entry == null)
                            return false;
                        CombatSync combat = CombatSync.Instance;
                        if (!FloorDropWorldRoutePolicy.MayUseWorldSnapshotRoute(
                                combat?.IsFloorDropNetId(entry.NetId) == true))
                            continue;
                        bool wasCollected =
                            combat?.IsCollectedDropNetId(entry.NetId) == true;
                        if (!IsDropListCurrent())
                            return false;
                        if (wasCollected)
                        {
                            continue;
                        }
                        Item item = decodedItems[i];
                        if (item == null || item.IsEmpty())
                            return false;

                        DropResGameObject existing = combat?.GetSnapshotDrop(entry.NetId) ?? FindMatchingExistingDrop(
                            existingDrops,
                            matchedDrops,
                            item,
                            entry);
                        if (!FloorDropWorldRoutePolicy.MayUseWorldSnapshotRoute(
                                combat?.IsFloorOwnedDrop(existing) == true))
                            continue;
                        if (!IsDropListCurrent())
                            return false;
                        if (existing != null)
                        {
                            Item previousItem = existing.res;
                            GameObject existingGameObject = existing.gameObject;
                            if (!IsDropMutationCurrent(
                                    existing, previousItem, existingGameObject))
                                return false;
                            matchedDrops.Add(existing);
                            existing.res = item;
                            existing.transform.position = ToUnityVector3(entry.Position);
                            // The drop's zone and its item's drop_zone_id are two
                            // fields and may differ on the host: the native save
                            // load (DropsList.FromGameSave) sets the item's from the
                            // point and the drop's from the save, which can be empty.
                            // The item keeps the host's document as sent (live 12-04:
                            // a loaded body read back "" against "morgue_outside" and
                            // every join was refused).
                            existing.zone_id = entry.ZoneId ?? string.Empty;
                            if (!IsDropMutationCurrent(
                                    existing, item, existingGameObject))
                                return false;
                            CombatSync.Instance?.RegisterSnapshotDrop(entry.NetId, existing);
                            if (!IsDropMutationCurrent(
                                    existing, item, existingGameObject))
                                return false;
                            continue;
                        }

                        if (!IsDropListCurrent())
                            return false;
                        // The native Drop writes the item's drop_zone_id from the
                        // point; the host's document is put back below.
                        string offeredItemZone = item.drop_zone_id;
                        DropResGameObject created = DropResGameObject.Drop(
                            ToUnityVector3(entry.Position),
                            item,
                            MainGame.me.world_root,
                            Direction.IgnoreDirection,
                            1f,
                            -1,
                            true,
                            true);

                        if (!IsDropListCurrent())
                            return false;

                        if (created != null)
                        {
                            // The native Drop factory may normalize or replace
                            // the input Item. Pin what it actually produced, then
                            // require that exact object/res pair to survive the
                            // callback-capable registration.
                            Item createdItem = created.res;
                            GameObject createdGameObject = created.gameObject;
                            if (!IsDropMutationCurrent(
                                    created, createdItem, createdGameObject))
                                return false;
                            CombatSync.Instance?.RegisterSnapshotDrop(entry.NetId, created);
                            if (!IsDropMutationCurrent(
                                    created, createdItem, createdGameObject))
                                return false;
                            created.zone_id = entry.ZoneId ?? string.Empty;
                            if (createdItem != null)
                            {
                                createdItem.drop_zone_id = offeredItemZone;
                            }
                        }
                    }
                }

                for (int i = 0; i < existingDrops.Count; i++)
                {
                    if (!IsSnapshotReceiveOperationPassiveCurrent(snapshot, receiveLease) ||
                        !ReferenceEquals(DropsList.me, list) ||
                        !ReferenceEquals(list.drops, dropsList))
                        return false;
                    DropResGameObject drop = existingDrops[i];
                    if (drop == null || matchedDrops.Contains(drop) ||
                        !ContainsReference(dropsList, drop))
                        continue;
                    // What may retire a drop the table does not describe is one
                    // linked rule (InventorySync.SnapshotDropRetirement.cs), so
                    // the boundary suite executes it. The loop reads its two
                    // cheapest facts here; the rule reads the drop's custody.
                    bool onWorldRoute = FloorDropWorldRoutePolicy.MayUseWorldSnapshotRoute(
                        CombatSync.Instance?.IsFloorOwnedDrop(drop) == true);
                    // P1-02: the host withholds a drop whose item holds a list the
                    // native item JSON cannot carry (CaptureDrops), so its absence
                    // from the snapshot says nothing about it: keep this copy.
                    bool withheld = NativeItemStateBoundary.HasNestedSecondary(drop.res, false);
                    if (SnapshotDropRetirementRule.Decide(ReadSnapshotDropRetirementFacts(
                            drop, onWorldRoute, withheld, receiveLease)) !=
                        SnapshotDropRetirementVerdict.Retire)
                        continue;

                    Item removalItem = drop.res;
                    GameObject removalGameObject = drop.gameObject;
                    if (!IsDropMutationCurrent(
                            drop, removalItem, removalGameObject))
                        return false;

                    Action<Item> notifyDropRemoved = removalItem == null
                        ? null
                        : (Action<Item>)WorldMap.OnDropItemRemoved;
                    if (!TryRunExactDropRemovalSink(
                            list,
                            dropsList,
                            drop,
                            removalItem,
                            removalGameObject,
                            IsDropOperationCurrent,
                            notifyDropRemoved))
                        return false;
                    if (removalItem != null)
                    {
                            if (!IsDropMutationCurrent(
                                    drop, removalItem, removalGameObject))
                                return false;
                    }
                    if (!IsDropMutationCurrent(
                            drop, removalItem, removalGameObject))
                        return false;
                    drop.is_collected = true;
                    if (!IsDropMutationCurrent(
                            drop, removalItem, removalGameObject))
                        return false;
                    drop.DestroyLinkedHint();
                    if (!IsDropMutationCurrent(
                            drop, removalItem, removalGameObject))
                        return false;
                    dropsList.Remove(drop);
                    if (ContainsReference(dropsList, drop) ||
                        !ReferenceEquals(drop.res, removalItem) ||
                        !ReferenceEquals(drop.gameObject, removalGameObject))
                        return false;
                    if (!IsDropListCurrent() ||
                        ContainsReference(dropsList, drop) ||
                        !ReferenceEquals(drop.res, removalItem) ||
                        !ReferenceEquals(drop.gameObject, removalGameObject))
                        return false;
                    Destroy(removalGameObject);
                    if (!IsDropListCurrent())
                        return false;
                }
                return IsDropListCurrent();
            }
            finally
            {
                CombatSync.PopDropCreateSuppression();
            }
        }

        // P1-02: the fallback for a full-snapshot row that no drop is bound
        // under. Which local drops may stand for the row at all is decided
        // here, next to the apply that relies on it. Which one is proven to be
        // the saved record the row names is decided by the linked selection in
        // InventorySync.SnapshotDropAdoption.cs, so the boundary suite runs the
        // same decision as the game. A nearest drop of the same kind is not
        // that record: without proof the row creates its own replica.
        private static DropResGameObject FindMatchingExistingDrop(
            List<DropResGameObject> existingDrops,
            HashSet<DropResGameObject> matchedDrops,
            Item incoming,
            InventoryDropEntry entry)
        {
            return FindProvenExistingDrop(
                existingDrops,
                candidate => IsSnapshotDropTakeCandidate(
                    candidate, matchedDrops, incoming, entry.NetId),
                entry);
        }

        // A drop that is collected, already taken by a row of this apply, off
        // the world route, of another kind, or bound under another name is
        // never a candidate. The name rule keeps two already distinct
        // same-kind corpses apart: the drop another name is bound to is that
        // name's, wherever it lies and whatever it holds.
        private static bool IsSnapshotDropTakeCandidate(
            DropResGameObject candidate,
            HashSet<DropResGameObject> matchedDrops,
            Item incoming,
            string incomingNetId)
        {
            if (candidate == null ||
                candidate.is_collected ||
                matchedDrops.Contains(candidate) ||
                !FloorDropWorldRoutePolicy.MayUseWorldSnapshotRoute(
                    CombatSync.Instance?.IsFloorOwnedDrop(candidate) == true) ||
                !RepresentsSameDrop(candidate.res, incoming))
            {
                return false;
            }

            string knownId = CombatSync.Instance?.GetKnownDropNetId(candidate);
            bool boundToAnotherName =
                !string.IsNullOrEmpty(incomingNetId) && !string.IsNullOrEmpty(knownId) &&
                !string.Equals(incomingNetId, knownId, StringComparison.Ordinal);
            return !boundToAnotherName;
        }

        // A cheap test of kind and count, so the proof never reads the document
        // of another kind of drop. It once decided adoption and was lenient in
        // the subtype because CombatSync's immediate create packet carries
        // only id/value. That reason is gone from here: a create-packet replica
        // is registered under its id when it spawns, so the snapshot finds it
        // by name (GetSnapshotDrop above), which never calls this test; and
        // sub_name is a serialized field, so a subtype mismatch also fails the
        // byte-equal document the proof asks for. The leniency now only widens
        // the kind pre-filter and cannot cause an adoption.
        private static bool RepresentsSameDrop(Item current, Item incoming)
        {
            if (current == null || incoming == null)
                return false;

            if (!string.Equals(current.id, incoming.id, StringComparison.Ordinal) ||
                current.value != incoming.value ||
                current.worker_unique_id != incoming.worker_unique_id)
            {
                return false;
            }

            return string.IsNullOrEmpty(current.sub_name) ||
                   string.IsNullOrEmpty(incoming.sub_name) ||
                   string.Equals(current.sub_name, incoming.sub_name, StringComparison.Ordinal);
        }

        private static void RedrawInventoryUi()
        {
            try
            {
                GUIElements gui = GUIElements.me;
                if (gui?.hud != null)
                {
                    gui.hud.Redraw();
                    gui.hud.Update();
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[InventorySync] Failed to redraw inventory UI: {ex.Message}");
            }
        }

        private static List<PersonalItemState> CapturePersonalItemState(Item playerData)
        {
            var result = new List<PersonalItemState>();
            if (playerData == null)
                return result;

            var visited = new HashSet<Item>(ReferenceComparer<Item>.Instance);
            CapturePersonalItemList(
                playerData.inventory,
                playerData,
                inSecondaryInventory: false,
                result,
                visited);
            CapturePersonalItemList(
                playerData.secondary_inventory,
                playerData,
                inSecondaryInventory: true,
                result,
                visited);
            return result;
        }

        private static void CapturePersonalItemList(
            List<Item> items,
            Item parent,
            bool inSecondaryInventory,
            List<PersonalItemState> result,
            HashSet<Item> visited)
        {
            if (items == null || result == null || visited == null)
                return;

            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null || !visited.Add(item))
                    continue;

                string itemJson;
                if (HasNestedSecondarySlotsOrInvalidTree(
                        item, rootSecondaryCarried: false))
                {
                    if (!TrySerializePersonalCheckpointItem(
                            item, () => true, out itemJson,
                            out string itemError))
                        throw new InvalidDataException(itemError);
                }
                else
                {
                    itemJson = SerializeItem(
                        item, ItemOwnershipContext.SteamIdCharacterState);
                }

                result.Add(new PersonalItemState
                {
                    Reference = item,
                    ParentReference = parent,
                    ItemId = item.id ?? string.Empty,
                    Json = itemJson,
                    Value = item.value,
                    EquippedAs = item.equipped_as,
                    InSecondaryInventory = inSecondaryInventory
                });
                CapturePersonalItemList(
                    item.inventory,
                    item,
                    inSecondaryInventory: false,
                    result,
                    visited);
                CapturePersonalItemList(
                    item.secondary_inventory,
                    item,
                    inSecondaryInventory: true,
                    result,
                    visited);
            }
        }

        private static bool TryResolveChestMovePlayer(
            ChestMoveCapture capture, out Item data, out GameSave save)
        {
            data = null;
            save = null;
            if (capture?.Actor == null ||
                !SteamIdCharacterResolver.TryResume(
                    capture.Actor, out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle, out WorldGameObject player,
                    out CharacterHandleFailure _) ||
                !ReferenceEquals(player?.data, capture.PlayerData) ||
                !ReferenceEquals(MainGame.me?.save, capture.PlayerSave))
            {
                return false;
            }
            data = player.data;
            save = capture.PlayerSave;
            return data != null && save != null;
        }

        private bool RestorePersonalInventoryDelta(ChestMoveCapture pending)
        {
            if (!TryReservePersonalChestRollback(pending) ||
                pending.PlayerItemsBefore == null ||
                pending.PlayerItemsAfter == null ||
                pending.PlayerEquippedItemsBefore == null ||
                pending.PlayerEquippedItemsAfter == null)
            {
                return false;
            }

            if (!TryResolveChestMovePlayer(pending, out Item playerData, out GameSave save))
                return false;

            // The same resolution, re-run before each personal write: the captured actor's
            // local character and its bag must still be the ones resolved here.
            Func<bool> rollbackCurrent = () =>
                TryResolveChestMovePlayer(pending, out Item currentData, out GameSave currentSave) &&
                ReferenceEquals(currentData, playerData) && ReferenceEquals(currentSave, save);
            if (!rollbackCurrent())
                return false;
            EnsureLocalContainerLists(playerData, rollbackCurrent);
            int optimisticCountDelta =
                GetCapturedPersonalItemCount(
                    pending.PlayerItemsAfter,
                    pending.ItemId) -
                GetCapturedPersonalItemCount(
                    pending.PlayerItemsBefore,
                    pending.ItemId);
            if (optimisticCountDelta == 0 && pending.RequestedCount > 0)
            {
                optimisticCountDelta = pending.RequestedToChest
                    ? -pending.RequestedCount
                    : pending.RequestedCount;
            }
            int currentCountBeforeRollback = playerData.GetTotalCount(
                pending.ItemId,
                true);
            long expectedCountLong =
                (long)currentCountBeforeRollback - optimisticCountDelta;
            int expectedCount = expectedCountLong <= 0L
                ? 0
                : expectedCountLong >= int.MaxValue
                    ? int.MaxValue
                    : (int)expectedCountLong;

            bool referenceRollbackSucceeded = true;
            object remoteApplyScope = BeginRemoteApplyScope();
            try
            {
                ReversePersonalItemDelta(
                    playerData,
                    pending.PlayerItemsBefore,
                    pending.PlayerItemsAfter,
                    rollbackCurrent);
            }
            catch (Exception ex)
            {
                referenceRollbackSucceeded = false;
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Reference-based personal inventory " +
                    $"rollback failed; applying semantic item-count fallback: " +
                    ex.Message);
            }

            try
            {
                ReverseEquippedItemDelta(
                    save,
                    pending.PlayerEquippedItemsBefore,
                    pending.PlayerEquippedItemsAfter,
                    rollbackCurrent);
            }
            catch (Exception ex)
            {
                referenceRollbackSucceeded = false;
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Could not restore equipped-item slots " +
                    $"during chest rollback: {ex.Message}");
            }

            bool countRollbackSucceeded;
            try
            {
                countRollbackSucceeded = RepairRejectedPersonalItemCount(
                    playerData,
                    pending,
                    expectedCount,
                    rollbackCurrent);
            }
            catch (Exception ex)
            {
                countRollbackSucceeded = false;
                CoopMod.Logger.LogError(
                    $"[InventorySync] Semantic item-count fallback failed for " +
                    $"rejected chest move: {ex}");
            }
            finally
            {
                EndRemoteApplyScope(remoteApplyScope);
            }

            if (!countRollbackSucceeded)
            {
                CoopMod.Logger.LogError(
                    $"[InventorySync] Could not reverse the optimistic personal " +
                    $"inventory delta for '{pending.ItemId}': current=" +
                    $"{playerData.GetTotalCount(pending.ItemId, true)}, " +
                    $"expected={expectedCount}");
                return false;
            }

            if (!referenceRollbackSucceeded)
            {
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Recovered rejected chest move " +
                    $"'{pending.ItemId}' with semantic count verification after " +
                    "the reference rollback failed");
            }

            try
            {
                RedrawInventoryUi();
                pending.Gui?.player_panel?.Redraw();
                TooltipsManager.Redraw();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug(
                    $"[InventorySync] Inventory UI redraw after chest rollback " +
                    $"was deferred: {ex.Message}");
            }

            JoinerProfileManager.NotifyPersonalInventoryChanged(
                "chest move delta rollback");
            pending.ResultRollbackApplied = true;
            return true;
        }

        private static bool RepairRejectedPersonalItemCount(
            Item playerData,
            ChestMoveCapture pending,
            int expectedCount,
            Func<bool> isCurrent)
        {
            if (playerData == null || pending == null ||
                string.IsNullOrEmpty(pending.ItemId) ||
                isCurrent == null || !isCurrent())
            {
                return false;
            }

            int currentCount = playerData.GetTotalCount(pending.ItemId, true);
            if (currentCount == expectedCount)
                return true;

            // A nested selected Item is an indivisible, reference-owned tree.
            // Never try to repair a failed tree rollback by adding or removing
            // an arbitrary same-id count; that could flatten, split, or move a
            // different personal item. The exact captured tree must be restored
            // by ReversePersonalItemDelta above.
            if (pending.NestedItemMove)
                return false;

            if (currentCount > expectedCount)
            {
                int leakedCount = currentCount - expectedCount;
                if (!playerData.RemoveItem(
                        pending.ItemId,
                        leakedCount,
                        null))
                {
                    return false;
                }

                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Removed leaked optimistic withdrawal " +
                    $"'{pending.ItemId}' x{leakedCount} after reference-based " +
                    "chest rollback could not identify the moved stack");
            }
            else
            {
                int missingCount = expectedCount - currentCount;
                Item restored = DeserializeItem(
                    pending.ItemJson,
                    ItemOwnershipContext.SteamIdCharacterState);
                if (restored == null || restored.IsEmpty() ||
                    !string.Equals(
                        restored.id,
                        pending.ItemId,
                        StringComparison.Ordinal))
                {
                    return false;
                }

                restored.value = missingCount;
                restored.equipped_as = ItemDefinition.EquipmentType.None;
                if (!playerData.AddItem(restored, true))
                    return false;

                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Restored rejected optimistic deposit " +
                    $"'{pending.ItemId}' x{missingCount} by serialized value " +
                    "after reference-based chest rollback lost the moved stack");
            }

            return playerData.GetTotalCount(pending.ItemId, true) ==
                   expectedCount;
        }

        private static void EnsureLocalContainerLists(Item item, Func<bool> isCurrent)
        {
            // Fail closed: a rollback that is no longer current initializes nothing.
            if (isCurrent == null || !isCurrent())
                throw new InvalidOperationException("the chest rollback is no longer current");
            // These are already captured live containers of the resumed local
            // character. Initialize only their direct lists; serialized rollback
            // items must still pass BoundedItemJson's ownership/tree validation.
            if (item.inventory == null)
                item.inventory = new List<Item>();
            if (item.secondary_inventory == null)
                item.secondary_inventory = new List<Item>();
        }

        private static void ReversePersonalItemDelta(
            Item playerData,
            List<PersonalItemState> before,
            List<PersonalItemState> after,
            Func<bool> isCurrent)
        {
            // Fail closed: a rollback that is no longer current writes nothing.
            if (isCurrent == null || !isCurrent())
                throw new InvalidOperationException("the chest rollback is no longer current");
            // ChestGUI runs synchronously, so the before/after reference identity
            // isolates the optimistic move from grants or other inventory mutations
            // that may arrive while the host decision is in flight. Reversing only
            // that delta preserves every unrelated item added or changed meanwhile.
            for (int i = 0; i < before.Count; i++)
            {
                PersonalItemState beforeState = before[i];
                PersonalItemState afterState = FindPersonalItemState(
                    after,
                    beforeState.Reference);
                Item current = FindCurrentPersonalItem(
                    playerData,
                    beforeState.Reference,
                    out List<Item> currentOwner);

                if (afterState == null)
                {
                    // The optimistic deposit removed this whole stack. Restore a
                    // clone only if the exact runtime item has not independently
                    // returned to personal inventory. A removed parent clone already
                    // contains its nested contents, so descendants are skipped.
                    if (current == null &&
                        !HasRemovedAncestor(beforeState, before, after))
                    {
                        if (!TryDeserializePersonalItemDocumentGuarded(
                                beforeState.Json, isCurrent,
                                out Item restored, out string error) ||
                            restored == null ||
                            !string.Equals(restored.id, beforeState.ItemId,
                                StringComparison.Ordinal) ||
                            restored.value != beforeState.Value)
                        {
                            throw new InvalidDataException(
                                string.IsNullOrEmpty(error)
                                    ? "the captured personal Item tree could not be restored exactly"
                                    : error);
                        }
                        Item currentParent = ResolveCurrentPersonalParent(
                            playerData,
                            beforeState.ParentReference);
                        if (currentParent == null)
                        {
                            throw new InvalidOperationException(
                                "the optimistic chest move removed an unknown " +
                                "personal inventory parent");
                        }

                        EnsureLocalContainerLists(currentParent, isCurrent);
                        List<Item> destination = beforeState.InSecondaryInventory
                            ? currentParent.secondary_inventory
                            : currentParent.inventory;
                        destination.Add(restored);
                    }
                    continue;
                }

                if (current == null)
                    continue;

                int optimisticValueDelta = afterState.Value - beforeState.Value;
                if (optimisticValueDelta != 0)
                {
                    long restoredValue = (long)current.value - optimisticValueDelta;
                    if (restoredValue <= 0L)
                    {
                        currentOwner.Remove(current);
                        continue;
                    }

                    current.value = restoredValue > int.MaxValue
                        ? int.MaxValue
                        : (int)restoredValue;
                }

                if (beforeState.EquippedAs != afterState.EquippedAs &&
                    current.equipped_as == afterState.EquippedAs)
                {
                    current.equipped_as = beforeState.EquippedAs;
                }
            }

            for (int i = 0; i < after.Count; i++)
            {
                PersonalItemState afterState = after[i];
                if (FindPersonalItemState(before, afterState.Reference) != null ||
                    HasAddedAncestor(afterState, before, after))
                {
                    continue;
                }

                Item current = FindCurrentPersonalItem(
                    playerData,
                    afterState.Reference,
                    out List<Item> currentOwner);
                if (current == null)
                    continue;

                // A newly withdrawn stack can have received an unrelated grant
                // while approval was pending. Remove only the optimistic quantity.
                long restoredValue = (long)current.value - afterState.Value;
                if (restoredValue <= 0L)
                {
                    currentOwner.Remove(current);
                }
                else
                {
                    current.value = restoredValue > int.MaxValue
                        ? int.MaxValue
                        : (int)restoredValue;
                }
            }
        }

        private static bool HasRemovedAncestor(
            PersonalItemState state,
            List<PersonalItemState> before,
            List<PersonalItemState> after)
        {
            Item parent = state.ParentReference;
            while (parent != null)
            {
                PersonalItemState parentBefore =
                    FindPersonalItemState(before, parent);
                if (parentBefore == null)
                    return false;
                if (FindPersonalItemState(after, parent) == null)
                    return true;
                parent = parentBefore.ParentReference;
            }

            return false;
        }

        private static bool HasAddedAncestor(
            PersonalItemState state,
            List<PersonalItemState> before,
            List<PersonalItemState> after)
        {
            Item parent = state.ParentReference;
            while (parent != null)
            {
                PersonalItemState parentAfter = FindPersonalItemState(after, parent);
                if (parentAfter == null)
                    return false;
                if (FindPersonalItemState(before, parent) == null)
                    return true;
                parent = parentAfter.ParentReference;
            }

            return false;
        }

        private static PersonalItemState FindPersonalItemState(
            List<PersonalItemState> states,
            Item reference)
        {
            for (int i = 0; i < states.Count; i++)
            {
                if (ReferenceEquals(states[i].Reference, reference))
                    return states[i];
            }

            return null;
        }

        private static Item FindCurrentPersonalItem(
            Item playerData,
            Item reference,
            out List<Item> owner)
        {
            owner = null;
            if (playerData == null || reference == null)
                return null;

            var visited = new HashSet<Item>(ReferenceComparer<Item>.Instance);
            Item found = FindCurrentPersonalItemRecursive(
                playerData.inventory,
                reference,
                visited,
                out owner);
            return found ?? FindCurrentPersonalItemRecursive(
                playerData.secondary_inventory,
                reference,
                visited,
                out owner);
        }

        private static Item FindCurrentPersonalItemRecursive(
            List<Item> items,
            Item reference,
            HashSet<Item> visited,
            out List<Item> owner)
        {
            owner = null;
            if (items == null)
                return null;

            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null)
                    continue;
                if (ReferenceEquals(item, reference))
                {
                    owner = items;
                    return item;
                }
                if (!visited.Add(item))
                    continue;

                Item found = FindCurrentPersonalItemRecursive(
                    item.inventory,
                    reference,
                    visited,
                    out owner);
                if (found != null)
                    return found;
                found = FindCurrentPersonalItemRecursive(
                    item.secondary_inventory,
                    reference,
                    visited,
                    out owner);
                if (found != null)
                    return found;
            }

            return null;
        }

        private static Item ResolveCurrentPersonalParent(
            Item playerData,
            Item capturedParent)
        {
            if (ReferenceEquals(playerData, capturedParent))
                return playerData;

            return FindCurrentPersonalItem(
                playerData,
                capturedParent,
                out List<Item> ignoredOwner);
        }

        private static void ReverseEquippedItemDelta(
            GameSave save,
            string[] before,
            string[] after,
            Func<bool> isCurrent)
        {
            if (save?.equipped_items == null)
                return;
            // Fail closed: a rollback that is no longer current writes no slot.
            if (isCurrent == null || !isCurrent())
                throw new InvalidOperationException("the chest rollback is no longer current");

            int slotCount = Math.Min(
                save.equipped_items.Length,
                Math.Min(before.Length, after.Length));
            for (int i = 0; i < slotCount; i++)
            {
                if (!string.Equals(before[i], after[i], StringComparison.Ordinal) &&
                    string.Equals(save.equipped_items[i], after[i], StringComparison.Ordinal))
                {
                    save.equipped_items[i] = before[i];
                }
            }
        }

        internal static string SerializeItem(
            Item item,
            ItemOwnershipContext context = ItemOwnershipContext.CampaignWorldState,
            Func<bool> isCurrent = null)
        {
            if (!IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException("Captured snapshot scope changed before Item serialization.");
            if (!NativeItemStateBoundary.TrySerialize(item, context, out string json, out string error))
                throw new InvalidDataException(error);
            if (!IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException("Captured snapshot scope changed during Item serialization.");
            return json;
        }

        /// <summary>
        /// Serializes a container root whose own secondary_inventory travels in a
        /// separate list (WGO entry SecondaryItemJsons). Only that root list is
        /// exempt from the nested-secondary refusal; every other node is checked
        /// as SerializeItem checks it. Use it only for a root: a carried item,
        /// a leaf or a drop must go through SerializeItem.
        /// </summary>
        private static string SerializeRootItem(
            Item item,
            ItemOwnershipContext context = ItemOwnershipContext.CampaignWorldState,
            Func<bool> isCurrent = null)
        {
            if (!IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException("Captured snapshot scope changed before Item serialization.");
            if (!NativeItemStateBoundary.TrySerializeRootWithCarriedSecondary(
                    item, context, out string json, out string error))
                throw new InvalidDataException(error);
            if (!IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException("Captured snapshot scope changed during Item serialization.");
            return json;
        }

        private static string SerializeWgoInventoryData(
            Item data,
            bool isLocalPlayerInventory,
            Func<bool> isCurrent = null)
        {
            if (!IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException("Captured snapshot scope changed before inventory serialization.");
            if (data == null)
                return string.Empty;

            if (!isLocalPlayerInventory)
                return SerializeRootItem(data, ItemOwnershipContext.CampaignWorldState, isCurrent);

            var inventoryOnly = new Item
            {
                inventory_size = data.inventory_size,
                inventory = data.inventory ?? new List<Item>()
            };

            return SerializeItem(
                inventoryOnly,
                ItemOwnershipContext.SteamIdCharacterState,
                isCurrent);
        }

        internal static Item DeserializeItem(string itemJson)
        {
            return DeserializeItem(
                itemJson,
                ItemOwnershipContext.CampaignWorldState);
        }

        private static Item DeserializeItem(
            string itemJson,
            ItemOwnershipContext ownershipContext)
        {
            if (BoundedItemJson.TryDeserialize(
                    itemJson,
                    emptyCreatesDefaultItem: true,
                    ownershipContext,
                    out Item item,
                    out string error))
            {
                return item;
            }

            throw new InvalidDataException(error);
        }

        private static Item DeserializeItemGuarded(
            string itemJson,
            Func<bool> isCurrent)
        {
            if (BoundedItemJson.TryDeserializeGuarded(
                    itemJson,
                    emptyCreatesDefaultItem: true,
                    ItemOwnershipContext.CampaignWorldState,
                    isCurrent,
                    out Item item,
                    out string error))
                return item;
            throw new InvalidDataException(error);
        }

        private static List<Item> DeserializeItemList(List<string> itemJsons)
        {
            return DeserializeItemList(
                itemJsons,
                ItemOwnershipContext.CampaignWorldState);
        }

        private static List<Item> DeserializeItemList(
            List<string> itemJsons,
            ItemOwnershipContext ownershipContext)
        {
            var result = new List<Item>();
            if (itemJsons == null)
                return result;

            for (int i = 0; i < itemJsons.Count; i++)
            {
                Item item = DeserializeItem(
                    itemJsons[i],
                    ownershipContext);
                if (item != null)
                {
                    result.Add(item);
                }
            }

            return result;
        }

        private static string BuildToolbarFingerprint(List<string> toolbarItems)
        {
            if (toolbarItems == null)
                return string.Empty;

            var builder = new StringBuilder();
            for (int i = 0; i < toolbarItems.Count; i++)
            {
                builder.Append(toolbarItems[i] ?? string.Empty).Append('|');
            }

            return builder.ToString();
        }

        private static byte[] SerializeSnapshot(InventorySnapshot snapshot)
        {
            if (!InventorySnapshotV2Codec.TryEncode(snapshot, out byte[] payload))
                throw new InvalidDataException("Inventory snapshot v2 could not be encoded safely.");
            return payload;
        }

        private static InventorySnapshot DeserializeSnapshot(byte[] payload)
        {
            if (!InventorySnapshotV2Codec.TryDecode(payload, out InventorySnapshot snapshot))
                throw new InvalidDataException("Inventory snapshot v2 frame is malformed.");

            snapshot.ToolbarFingerprint = BuildToolbarFingerprint(snapshot.ToolbarItems);
            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
            {
                InventoryWgoEntry entry = snapshot.WgoEntries[i];
                entry.Key = BuildWgoKey(entry.IsLocalPlayerInventory, entry.UniqueId,
                    entry.ObjId, entry.CustomTag, ToUnityVector3(entry.Position));
            }
            for (int i = 0; i < snapshot.Drops.Count; i++)
            {
                InventoryDropEntry entry = snapshot.Drops[i];
                if (entry.NetId.Length > 0 && !CombatSync.IsValidDropNetId(entry.NetId))
                    throw new InvalidDataException("Invalid drop network identity");
                entry.Fingerprint = BuildDropFingerprint(entry);
            }
            snapshot.DropsFingerprint = BuildDropsFingerprint(snapshot.Drops);
            return snapshot;
        }

        private static InventorySnapshotV2Codec.Vector3Value ToWireVector3(Vector3 value) =>
            new InventorySnapshotV2Codec.Vector3Value
            {
                X = value.x,
                Y = value.y,
                Z = value.z
            };

        private sealed class ReferenceComparer<T> : IEqualityComparer<T>
            where T : class
        {
            public static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();

            public bool Equals(T x, T y) => ReferenceEquals(x, y);

            public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
