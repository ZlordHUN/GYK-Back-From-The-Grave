using System;
using System.Collections.Generic;
using System.IO;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync : PeriodicSyncBehaviour
    {
        public static CraftSync Instance => GetInstance<CraftSync>();
        internal object SnapshotSubscriptionToken => StateReceiverSubscriptionCycle;

        // The session stamp of every craft frame the session writer sends. It must equal CraftSnapshotCodec.PayloadVersion (version 9).
        private const byte PayloadVersion = 9;
        private const byte SubSnapshot = 0;
        private const byte SubCraftFinished = 1;
        private const byte SubAuthorityClaim = 2;
        private const byte SubAuthorityRelease = 3;
        private const byte SubLeaseRequest = 4;
        private const byte SubLeaseDecision = 5;
        private const float LocalAuthorityReleaseSeconds = 0.5f;
        private const float StationLeaseSeconds = 12f;
        private const float PendingLeaseRequestSeconds = 5f;
        private const float RejectedLeaseRetrySeconds = 2f;
        private const float CompletedLeaseGraceSeconds = 30f;
        // The holder's game leaves the station at each item's End and asks
        // for it again once its half-second release grace is over
        // (LocalAuthorityReleaseSeconds), so that request arrives well
        // inside this. A holder whose game never says it stopped keeps the
        // station from the other players no longer than this.
        private const float ItemBoundaryHoldSeconds = 3f;
        private const string CraftIdentityExhaustedReason = "station lease identity limit reached; reload the campaign";
        private const string StationStatePendingReason = "station state not yet sent";
        private const float DeferredActionLeaseMarginSeconds = 4f;

        private readonly HashSet<long> dirtyWgoUniqueIds = new HashSet<long>();
        // Stations whose unsent change includes one the host made itself, rather
        // than one it only took from the holder's own state or release.
        private readonly HashSet<long> unsentHostChanges = new HashSet<long>();
        private const float PendingStateRetrySeconds = .5f;
        private readonly HashSet<long> locallyOwnedCrafts = new HashSet<long>();
        private readonly Dictionary<long, float> localAuthorityReleaseAt =
            new Dictionary<long, float>();
        private readonly Dictionary<long, ulong> remoteCraftAuthority =
            new Dictionary<long, ulong>();
        private readonly HashSet<long> remoteUnversionedCraftAuthority = new HashSet<long>();
        private readonly Dictionary<long, float> remoteCraftAuthorityExpiresAt =
            new Dictionary<long, float>();
        private Dictionary<long, uint> stationLeaseRevisions =
            new Dictionary<long, uint>();
        private readonly Dictionary<long, ClientLease> clientStationLeases =
            new Dictionary<long, ClientLease>();
        private readonly Dictionary<long, PendingLeaseRequest> pendingLeaseRequests =
            new Dictionary<long, PendingLeaseRequest>();
        private readonly Dictionary<long, float> stationLeaseRetryAt =
            new Dictionary<long, float>();
        private readonly Dictionary<long, float> stationBusyMessageAt =
            new Dictionary<long, float>();
        private readonly Dictionary<long, ReleasedRemoteLease> recentlyReleasedRemoteLeases =
            new Dictionary<long, ReleasedRemoteLease>();
        private readonly Dictionary<long, string> locallyCompletedOperations =
            new Dictionary<long, string>();
        private readonly List<long> expiredRemoteLeaseIds = new List<long>();
        // Client: stations this game left at an item's End while the same
        // craft went on, until when the host holds each one for it, and
        // whether this player has stopped working it since.
        private readonly Dictionary<long, ItemBoundaryRelease> itemBoundaryReleases =
            new Dictionary<long, ItemBoundaryRelease>();
        private readonly List<long> expiredItemBoundaryReleaseIds = new List<long>();
        // Host: stations its own player left at an item's End while the same
        // recipe went on, each until the half-second release grace that End
        // started is over (HoldsOwnItemBoundary).
        private readonly Dictionary<long, ItemBoundaryRelease> hostItemBoundaries =
            new Dictionary<long, ItemBoundaryRelease>();
        // Host: the exact pre-call state changed when one tool invocation took
        // a station for its own player. The Harmony invocation carries this
        // token through its finalizer; a registry lets a native start invalidate
        // only the token for its own station, without one station overwriting
        // another invocation's cleanup state.
        internal sealed class HostWorkFrameToken
        {
            internal object Target;
            internal bool HadOwner;
            internal bool HadGrace;
            internal float Grace;
            internal bool HadReleased;
            internal object Released;
            internal bool HadBoundary;
            internal object Boundary;
        }
        private readonly Dictionary<long, HostWorkFrameToken> activeHostWorkFrames =
            new Dictionary<long, HostWorkFrameToken>();
        // Host: a booked completion changed a station's state; send it on the
        // next frame, ahead of the echo pause and the holder's next request.
        private bool publishBookedCompletion;
        private readonly List<DeferredStationAction> deferredStationActions = new List<DeferredStationAction>();
        private const int MaxDeferredStationActions = 64;
        private bool isApplyingRemoteCraftState;
        private bool isApplyingRemoteCraftCompletion;

        private sealed class ClientLease
        {
            public uint Revision;
            public float ExpiresAt;
        }

        private sealed class ItemBoundaryRelease
        {
            public float ExpiresAt;
            public bool Stopped;
            public CraftEventTarget Target;
            public string CraftId;
        }

        private sealed class DeferredStationAction
        {
            internal CraftComponent Craft;
            internal Action Action;
            internal CraftEventTarget Target;
            internal ActorOperationSessionBinding Session;
            internal ClientLease Lease;
            internal uint LeaseRevision;
        }

        internal enum CancelDialogDisposition
        {
            RunNative,
            Refused,
            Replace
        }

        private sealed class StationCancelDialogProof
        {
            internal CraftEventTarget Target;
            internal CraftComponent Craft;
            internal CraftDefinition Recipe;
            internal string RecipeId;
            internal int Amount;
            internal bool WasCrafting;
            internal List<CraftComponent.CraftQueueItem> Queue;
            internal CraftComponent.CraftQueueItem[] QueueEntries;
            internal Action Continuation;
            internal ActorOperationSessionBinding Session;
            internal ClientLease Lease;
            internal uint LeaseRevision;
            internal bool Host;
            // Phase A (A13e): the dialog was opened on a craft whose materials another player's game holds; its
            // confirmation starts a settlement and the cancel waits for the host's verdict.
            internal bool Foreign;
        }

        private sealed class PendingLeaseRequest
        {
            public uint RequestId;
            public float SentAt;
            public CraftComponent Craft;
            public Action Resume;
            public Action Failed;
            public CraftEventTarget Target;
            public AutopsyBodySnapshot AutopsyBody;
            public CraftDefinition AutopsyRecipe;
            public byte Intent;
        }

        private sealed class ReleasedRemoteLease
        {
            public ulong OwnerSteamId;
            public uint Revision;
            public float ExpiresAt;
            public bool Unversioned;
            // An item-boundary hold, recorded when the host books an item
            // and the station goes on crafting the same recipe. It keeps the
            // station for the same holder, for ItemBoundaryHoldSeconds and
            // only while the station still crafts CraftId, so that no other
            // player is granted it before the holder's own request for the
            // next item. It admits no versioned completion; while it lasts, a
            // revision-0 completion of CraftId is admitted from the holder only
            // (its next item can end before its next grant) and leaves it in
            // place. The holder's next grant, a release from the holder (its
            // game sends one when its player stops) or its departure drops it.
            public bool AfterCompletion;
            public string CraftId;
            public CraftEventTarget Target;
            // Phase A SAVECUT: when the record was made (the host's clock) and whether it was made by an expiry.
            public float ReleasedAt;
            public bool ByExpiry;
        }

        // The ownership lifetime of the canonical station a start is about
        // to renew. A callback may revoke, hand off, or reacquire this station
        // while its item documents are being read. The revision distinguishes
        // a release/regrant ABA even when the same peer ends up holding it.
        private sealed class PayerAuthoritySnapshot
        {
            internal long UniqueId;
            internal bool HasRemoteOwner;
            internal ulong RemoteOwner;
            internal bool HasRemoteExpiry;
            internal float RemoteExpiry;
            internal bool RemoteUnversioned;
            internal bool LocallyOwned;
            internal bool HasLocalRelease;
            internal float LocalRelease;
            internal bool HasRevision;
            internal uint Revision;
            internal Dictionary<long, uint> RevisionTable;

            internal static PayerAuthoritySnapshot Capture(CraftSync receiver, long uniqueId)
            {
                if (receiver == null || uniqueId <= 0L) return null;
                var result = new PayerAuthoritySnapshot
                {
                    UniqueId = uniqueId,
                    HasRemoteOwner = receiver.remoteCraftAuthority.TryGetValue(uniqueId, out ulong owner),
                    RemoteOwner = owner,
                    HasRemoteExpiry = receiver.remoteCraftAuthorityExpiresAt.TryGetValue(uniqueId, out float expiry),
                    RemoteExpiry = expiry,
                    RemoteUnversioned = receiver.remoteUnversionedCraftAuthority.Contains(uniqueId),
                    LocallyOwned = receiver.locallyOwnedCrafts.Contains(uniqueId),
                    HasLocalRelease = receiver.localAuthorityReleaseAt.TryGetValue(uniqueId, out float releaseAt),
                    LocalRelease = releaseAt,
                    RevisionTable = receiver.stationLeaseRevisions
                };
                result.HasRevision = result.RevisionTable != null &&
                    result.RevisionTable.TryGetValue(uniqueId, out result.Revision);
                return result;
            }

            internal bool IsCurrent(CraftSync receiver)
            {
                if (receiver == null || UniqueId <= 0L ||
                    !ReferenceEquals(receiver.stationLeaseRevisions, RevisionTable)) return false;
                bool hasOwner = receiver.remoteCraftAuthority.TryGetValue(UniqueId, out ulong owner);
                bool hasExpiry = receiver.remoteCraftAuthorityExpiresAt.TryGetValue(UniqueId, out float expiry);
                bool hasLocalRelease = receiver.localAuthorityReleaseAt.TryGetValue(UniqueId, out float releaseAt);
                uint revision = 0U;
                bool hasRevision = RevisionTable != null &&
                    RevisionTable.TryGetValue(UniqueId, out revision);
                if (hasOwner != HasRemoteOwner || owner != RemoteOwner ||
                    hasExpiry != HasRemoteExpiry || hasExpiry && !expiry.Equals(RemoteExpiry) ||
                    receiver.remoteUnversionedCraftAuthority.Contains(UniqueId) != RemoteUnversioned ||
                    receiver.locallyOwnedCrafts.Contains(UniqueId) != LocallyOwned ||
                    hasLocalRelease != HasLocalRelease || hasLocalRelease && !releaseAt.Equals(LocalRelease) ||
                    hasRevision != HasRevision || hasRevision && revision != Revision) return false;
                return !hasOwner || !hasExpiry || Time.realtimeSinceStartup < expiry;
            }
        }

        internal sealed class LocalCraftCompletion
        {
            internal object NativeScope;
            internal bool NativeBookkeepingSucceeded;
            internal object Context;
            internal object Target;
            internal object Transition;
            internal bool Consumed;
            public CraftDefinition Craft;
            public string CraftId;
            public uint LeaseRevision;
            public long UniqueId;
            public string ObjId;
            public string CustomTag;
            public Vector3 Position;
            // Phase B STORY-03 (B4): the operation of the job this completion finishes, as it was when the completion was observed.
            public ulong OperationId;
        }

        internal enum StationLeaseDisposition
        {
            Granted,
            Blocked,
            RequestRequired
        }

        protected override string LogPrefix => "[CraftSync]";
        protected override bool UsesSpecializedSequenceCustody => true;
        protected override float SyncIntervalSeconds => 2f;

        protected override void OnPeriodicSyncEnabled()
        {
            craftSnapshotCycle = new object();
            ResetCraftSnapshotSending();
            ResetCraftSessionOperations();
            settleAskRegistration = SaveCutItemHold.RegisterAskPreparer(SettleAskLane, PrepareSettleAsk);
            leaseAskRegistration = SaveCutItemHold.RegisterAskPreparer(LeaseAskLane, PrepareLeaseAsk);
        }

        protected override void OnSyncDisabled()
        {
            SaveCutItemHold.UnregisterAskPreparer(SettleAskLane, settleAskRegistration);
            settleAskRegistration = null;
            SaveCutItemHold.UnregisterAskPreparer(LeaseAskLane, leaseAskRegistration);
            leaseAskRegistration = null;
            craftSnapshotCycle = new object();
            ResetCraftSnapshotSending();
            ResetCraftSessionOperations();
        }

        private void ResetCraftSessionOperations()
        {
            activeAutopsy = null;
            nextAutopsyDiagnosticAt = nextAutopsyFeedbackAt = 0f;
            autopsyInventoryOwners.Clear();
            presentedCraftStates.Clear();
            InvalidateNativeCraftCompletions();
            ResetLocalCraftEnds();
            ResetPendingCraftWorkReleases();
            dirtyWgoUniqueIds.Clear();
            unsentHostChanges.Clear();
            locallyOwnedCrafts.Clear();
            localAuthorityReleaseAt.Clear();
            remoteCraftAuthority.Clear();
            remoteUnversionedCraftAuthority.Clear();
            remoteCraftAuthorityExpiresAt.Clear();
            clientStationLeases.Clear();
            pendingLeaseRequests.Clear();
            stationLeaseRetryAt.Clear();
            stationBusyMessageAt.Clear();
            recentlyReleasedRemoteLeases.Clear();
            locallyCompletedOperations.Clear();
            expiredRemoteLeaseIds.Clear();
            itemBoundaryReleases.Clear();
            hostItemBoundaries.Clear();
            activeHostWorkFrames.Clear();
            expiredItemBoundaryReleaseIds.Clear();
            publishBookedCompletion = false;
            deferredStationActions.Clear();
            completionResends.Clear();
            cancelCustodyFaultLogged = false;
            ResetSettlementState();
            // These are stack guards, not session state. A native callback may
            // disable/re-enable this component before its caller unwinds.
        }

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnCraftSyncReceived -= OnCraftSyncReceived;
                SteamP2PManager.Instance.OnCraftSyncReceived += OnCraftSyncReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnCraftSyncReceived -= OnCraftSyncReceived;
            }
        }

        protected override bool ShouldUpdate()
        {
            TickAutopsy();
            PruneExpiredItemBoundaryReleases(Time.realtimeSinceStartup);
            bool ready = MainGame.me != null && MainGame.game_started;
            // WP-6 stage 1: the custody source is installed on this system's first update, before the host's binding
            // tick and its reconcile run ahead of any settlement order.
            if (ready && !payerCustodyInstalled)
            {
                payerCustodyInstalled = true;
                PayerCustodyInstaller?.Invoke();
            }
            if (ready) CraftPayerCustodyBinder.Tick();
            if (ready) CampaignRecordsBinder.Tick();
            if (ready) UpdateHostCustodyRecords();
            if (ready) RunDeferredStationActions();
            if (ready) RunHostSettledActions();
            if (ready) RunSettleOrders();
            if (ready) TickSettlements();
            if (ready) RunCompletionResends();
            if (ready) PublishBookedCompletion();
            return ready;
        }

        /// <summary>
        /// Host: send the state a booked completion left on its station on the
        /// first frame after it, even inside the echo pause the holder's own
        /// snapshot set. Every other player then sees the next item, and the
        /// holder's request for it, made when its half-second release grace
        /// ends, does not find the change unsent and is not refused for it.
        /// </summary>
        private void PublishBookedCompletion()
        {
            if (!publishBookedCompletion || GlobalRemoteApplyActive) return;
            publishBookedCompletion = false;
            if (IsHost) SendLocalSnapshot(force: true);
        }

        /// <summary>
        /// Queue a granted station action for this component's next ready frame.
        /// A grant arrives inside the craft message handler, where a snapshot
        /// cannot be sent but an event can, so a cancel run there would send its
        /// release before its final state. A session reset drops the queue; an
        /// action that cannot be queued, or that throws, releases its station.
        /// </summary>
        internal void DeferStationAction(CraftComponent craft, Action action)
        {
            if (action == null || !TryCaptureCraftEventTarget(craft, out CraftEventTarget target)) return;
            DeferStationAction(craft, action, target);
        }

        private void DeferStationAction(CraftComponent craft, Action action, CraftEventTarget target)
        {
            if (action == null || !TryCaptureDeferredStationLease(craft, target, out ClientLease lease)) return;
            if (deferredStationActions.Count >= MaxDeferredStationActions)
            {
                WarnCraftSnapshot("A granted station action was dropped: too many are waiting for the next frame.");
                ReleaseCapturedStationLease(craft, target, lease);
                if (target.IsCurrent())
                    TryShowStationRefusal(target.UniqueId,
                        "Too many workstation actions are waiting. Try again in a moment.", "Wait a moment");
                return;
            }
            deferredStationActions.Add(new DeferredStationAction
            {
                Craft = craft,
                Action = action,
                Target = target,
                Session = target.Context.Session,
                Lease = lease,
                LeaseRevision = lease.Revision
            });
        }

        private void RunDeferredStationActions()
        {
            if (deferredStationActions.Count == 0 || !IsStateReceiverReady || flushingCraftWorkReleases ||
                handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot || maintainingCraftSnapshot ||
                dispatchingCraftSnapshot || isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion ||
                GlobalRemoteApplyActive)
                return;
            var actions = deferredStationActions.ToArray();
            deferredStationActions.Clear();
            for (int i = 0; i < actions.Length; i++)
            {
                DeferredStationAction pending = actions[i];
                CraftComponent craft = pending.Craft;
                // The host lets a lease lapse 12 seconds after its last news of
                // the holder. An action that waited most of that (the game was
                // not ready) could act on a station the host has taken back.
                if (!IsCurrentDeferredStationAction(pending))
                {
                    if (IsAuthorizedDeferredStationTarget(pending.Craft, pending.Target) &&
                        ReferenceEquals(pending.Session, pending.Target.Context.Session))
                    {
                        if (!IsSameCapturedClientLease(pending))
                            RetireStaleClientStationOwnership(pending.Target.UniqueId, Time.realtimeSinceStartup);
                        else
                            ReleaseCapturedStationLease(craft, pending.Target, pending.Lease);
                    }
                    continue;
                }
                try { pending.Action(); }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} A granted station action failed: {ex.Message}");
                    // Hand back what the action changed before it failed, so the
                    // host takes that state instead of keeping its own.
                    if (!IsCurrentDeferredStationAction(pending))
                        continue;
                    if (HoldsStation(craft)) HandBackStation(craft);
                    else ReleaseCapturedStationLease(craft, pending.Target, pending.Lease);
                }
            }
        }

        private bool TryCaptureDeferredStationLease(
            CraftComponent craft,
            CraftEventTarget target,
            out ClientLease lease)
        {
            lease = null;
            if (IsHost || craft == null || target == null || !IsDeferredTargetCurrent(craft, target) ||
                !locallyOwnedCrafts.Contains(target.UniqueId) ||
                !clientStationLeases.TryGetValue(target.UniqueId, out lease) ||
                Time.realtimeSinceStartup + DeferredActionLeaseMarginSeconds >= lease.ExpiresAt)
            {
                lease = null;
                return false;
            }
            ClientLease captured = lease;
            uint revision = captured.Revision;
            if (!IsAuthorizedDeferredStationTarget(craft, target) ||
                !locallyOwnedCrafts.Contains(target.UniqueId) ||
                !clientStationLeases.TryGetValue(target.UniqueId, out ClientLease current) ||
                !ReferenceEquals(current, captured) || current.Revision != revision ||
                Time.realtimeSinceStartup + DeferredActionLeaseMarginSeconds >= current.ExpiresAt)
            {
                lease = null;
                return false;
            }
            return true;
        }

        private bool IsCurrentDeferredStationAction(DeferredStationAction pending)
        {
            if (pending == null || pending.Craft == null || pending.Lease == null ||
                pending.Lease.Revision != pending.LeaseRevision || !IsDeferredTargetCurrent(pending) ||
                !IsAuthorizedDeferredStationTarget(pending.Craft, pending.Target) ||
                !ReferenceEquals(pending.Session, pending.Target.Context.Session))
                return false;
            return locallyOwnedCrafts.Contains(pending.Target.UniqueId) && IsSameCapturedClientLease(pending) &&
                Time.realtimeSinceStartup + DeferredActionLeaseMarginSeconds < pending.Lease.ExpiresAt;
        }

        private bool IsAuthorizedDeferredStationTarget(CraftComponent craft, CraftEventTarget target)
        {
            if (!IsDeferredTargetCurrent(craft, target)) return false;
            Func<bool> targetIsCurrent = () => IsDeferredTargetCurrent(craft, target);
            return target.Context.Authorize(targetIsCurrent, outgoing: true) && targetIsCurrent();
        }

        private bool IsDeferredTargetCurrent(DeferredStationAction pending) =>
            pending != null && IsDeferredTargetCurrent(pending.Craft, pending.Target) &&
            ReferenceEquals(pending.Session, pending.Target.Context.Session);

        private bool IsDeferredTargetCurrent(CraftComponent craft, CraftEventTarget target) =>
            craft != null && target != null && ReferenceEquals(target.Craft, craft) &&
            ReferenceEquals(target.Context.Receiver, this) && !target.Context.Host &&
            target.UniqueId > 0L && craft.wgo != null && craft.wgo.unique_id == target.UniqueId &&
            target.Context.Session != null &&
            target.Context.Transport.IsStateReceiverSessionBound(target.Context.Session) && target.IsCurrent();

        private bool IsSameCapturedClientLease(DeferredStationAction pending) =>
            pending != null && pending.Target != null &&
            clientStationLeases.TryGetValue(pending.Target.UniqueId, out ClientLease current) &&
            ReferenceEquals(current, pending.Lease) && current.Revision == pending.LeaseRevision;

        /// <summary>Whether this game holds the station's work right now.</summary>
        internal bool HoldsStation(CraftComponent craft) =>
            craft?.wgo != null && locallyOwnedCrafts.Contains(craft.wgo.unique_id);

        protected override bool ShouldSend() =>
            MainGame.me != null && MainGame.game_started;

        protected override bool CanSendPeriodicSnapshot => true;

        internal bool IsApplyingRemoteCraftState =>
            isApplyingRemoteCraftState;

        internal static bool IsApplyingRemoteCraftCompletion =>
            Instance?.isApplyingRemoteCraftCompletion == true;

        /// <summary>
        /// Gate a player-driven station start or active work action before vanilla
        /// mutates state. The host grants one short-lived lease per station; a client
        /// resumes the suppressed call only after that grant arrives.
        /// </summary>
        internal bool TryAcquireStationLease(
            CraftComponent craft,
            CraftDefinition intendedCraft,
            Action resumeAfterGrant)
        {
            StationLeaseDisposition disposition =
                PrepareStationLease(craft, intendedCraft);
            if (disposition == StationLeaseDisposition.RequestRequired)
                RequestStationLease(craft, intendedCraft, resumeAfterGrant);
            // A start refused because the station or session is not ready asked for
            // nothing and said nothing; the player gets the game's feedback.
            else if (disposition == StationLeaseDisposition.Blocked && lastStationBlock == StationBlock.NotReady)
                ReportStationNotReady(craft);
            return disposition == StationLeaseDisposition.Granted;
        }

        /// <summary>
        /// Determine whether a station call may proceed without allocating a
        /// continuation callback. The tool-use hot path calls this every frame,
        /// with <paramref name="continuingWork"/> set: only that work may go on
        /// across a client's own item boundary without asking. A start (picked,
        /// queued, or the game's own Craft, such as a recipe's craft after
        /// finish) asks the host there. On the host, that work frame takes the
        /// station back across the host player's own item boundary, unless its
        /// player stopped since the item End.
        /// </summary>
        internal StationLeaseDisposition PrepareStationLease(
            CraftComponent craft,
            CraftDefinition intendedCraft,
            bool continuingWork = false)
        {
            return PrepareStationLeaseCore(craft, intendedCraft, continuingWork, out _);
        }

        /// <summary>
        /// Prepare one native tool invocation and return its host cleanup token.
        /// Only the caller that receives the token may settle this invocation.
        /// </summary>
        internal StationLeaseDisposition PrepareStationLeaseForToolWorkFrame(
            CraftComponent craft,
            CraftDefinition intendedCraft,
            out HostWorkFrameToken workFrameToken)
        {
            return PrepareStationLeaseCore(craft, intendedCraft, true, out workFrameToken);
        }

        private StationLeaseDisposition PrepareStationLeaseCore(
            CraftComponent craft,
            CraftDefinition intendedCraft,
            bool continuingWork,
            out HostWorkFrameToken workFrameToken)
        {
            workFrameToken = null;
            lastStationBlock = StationBlock.None;
            if (!IsSyncEnabled || !IsOnline || isApplyingRemoteCraftState || craft == null)
                return StationLeaseDisposition.Granted;
            if (!TryCaptureCraftEventTarget(craft, out var target))
            {
                lastStationBlock = StationBlock.NotReady;
                return StationLeaseDisposition.Blocked;
            }
            bool arbitrate = ShouldArbitrateStation(craft, intendedCraft);
            if (!target.IsCurrent())
            {
                lastStationBlock = StationBlock.NotReady;
                return StationLeaseDisposition.Blocked;
            }
            if (!arbitrate)
            {
                RevokeReleasedCraftCompletionForLocalStart(craft);
                return StationLeaseDisposition.Granted;
            }

            long uniqueId = craft.wgo.unique_id;
            float now = Time.realtimeSinceStartup;

            if (IsHost ? ShouldPreserveLocalCraftState(uniqueId) :
                ContinuesLocalStationWork(target, craft, uniqueId, continuingWork))
            {
                if (IsHost)
                {
                    // The host's own player works on across its item boundary:
                    // this work frame takes the station again at once, so no
                    // gap is left between the hold its End started and its
                    // next item. A start, or a work frame after its player
                    // stopped since the End, takes nothing here.
                    if (continuingWork && HoldsOwnItemBoundary(target, now, out ItemBoundaryRelease boundary) &&
                        !boundary.Stopped)
                    {
                        HostWorkFrameToken frame = CaptureHostWorkFrame(target, uniqueId);
                        locallyOwnedCrafts.Add(uniqueId);
                        localAuthorityReleaseAt.Remove(uniqueId);
                        recentlyReleasedRemoteLeases.Remove(uniqueId);
                        hostItemBoundaries.Remove(uniqueId);
                        RegisterHostWorkFrame(uniqueId, frame);
                        workFrameToken = frame;
                    }
                    else recentlyReleasedRemoteLeases.Remove(uniqueId);
                }
                return StationLeaseDisposition.Granted;
            }

            if (IsHost)
            {
                // Phase A SAVECUT (option A): while the item hold is on, the host's own start takes no station and
                // changes nothing; it is answered as a busy station.
                if (SaveCutItemHold.IsHolding)
                {
                    lastStationBlock = StationBlock.Busy;
                    return StationLeaseDisposition.Blocked;
                }
                ExpireRemoteLease(uniqueId, now);
                if (!target.IsCurrent())
                {
                    lastStationBlock = StationBlock.NotReady;
                    return StationLeaseDisposition.Blocked;
                }
                if (remoteCraftAuthority.TryGetValue(uniqueId, out ulong owner))
                {
                    LogStationBusy(craft, owner, target);
                    lastStationBlock = StationBlock.Busy;
                    return StationLeaseDisposition.Blocked;
                }

                // Between two items of a client's craft the host holds the
                // station for that client's next request, briefly.
                if (TryGetItemBoundaryHold(target, now, out ReleasedRemoteLease hold))
                {
                    LogStationBusy(craft, hold.OwnerSteamId, target);
                    lastStationBlock = StationBlock.Busy;
                    return StationLeaseDisposition.Blocked;
                }

                // The tool's work frame takes the station before its tool
                // starts; its invocation finalizer settles the take if it did not.
                HostWorkFrameToken frame = continuingWork ? CaptureHostWorkFrame(target, uniqueId) : null;
                locallyOwnedCrafts.Add(uniqueId);
                localAuthorityReleaseAt.Remove(uniqueId);
                recentlyReleasedRemoteLeases.Remove(uniqueId);
                if (frame != null)
                {
                    RegisterHostWorkFrame(uniqueId, frame);
                    workFrameToken = frame;
                }
                return StationLeaseDisposition.Granted;
            }

            if (clientStationLeases.TryGetValue(uniqueId, out ClientLease lease))
            {
                if (now < lease.ExpiresAt)
                    return StationLeaseDisposition.Granted;
                clientStationLeases.Remove(uniqueId);
            }

            if (pendingLeaseRequests.TryGetValue(uniqueId, out PendingLeaseRequest pending))
            {
                if (now - pending.SentAt < PendingLeaseRequestSeconds)
                {
                    lastStationBlock = StationBlock.Waiting;
                    return StationLeaseDisposition.Blocked;
                }
                pendingLeaseRequests.Remove(uniqueId);
            }

            if (stationLeaseRetryAt.TryGetValue(uniqueId, out float retryAt))
            {
                if (now < retryAt)
                {
                    lastStationBlock = StationBlock.RetryDelay;
                    return StationLeaseDisposition.Blocked;
                }
                stationLeaseRetryAt.Remove(uniqueId);
            }

            return StationLeaseDisposition.RequestRequired;
        }

        /// <summary>
        /// Gate a craft cancel, the queue panel's delete and the cancel dialog
        /// before the game refunds the craft's used items or a gratitude entry's
        /// points. A client may change only work it holds, because a client that
        /// does not hold a station publishes nothing for it: its refund would be a
        /// second copy while the host kept the craft. Given an action, a client
        /// without the station asks for it and the action runs after the grant;
        /// without one it is refused. The host may change a station no client
        /// holds.
        /// Phase A (A13d): an action that ends the running craft
        /// (<paramref name="cancelsRunningCraft"/>, which a queued entry's delete is not)
        /// is not run on a game that holds no record of the materials the craft took
        /// (<see cref="CancelWouldStrandMaterials"/>), the host's included, before the station is
        /// asked for: only the craft's own player cancels it, and anyone may still finish it.
        /// Phase A (A13e): such a game asks the host to have the payer's game take its materials
        /// back first (<see cref="BeginForeignCancel"/>), and its action runs once the host says
        /// they are back, under the lease that settlement granted (<see cref="HoldsSettlementLease"/>).
        /// A game that cannot read its own record still refuses at once.
        /// </summary>
        internal bool MayCancelStationWork(CraftComponent craft, Action resumeAfterGrant = null,
            bool cancelsRunningCraft = true, bool returnsGratitude = false)
        {
            if (!IsSyncEnabled || !IsOnline || isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion ||
                GlobalRemoteApplyActive || craft == null || !ShouldArbitrateStation(craft, craft.current_craft))
                return true;
            if (!TryCaptureCraftEventTarget(craft, out var target) || !target.IsCurrent())
            {
                ReportStationNotReady(craft);
                return false;
            }

            // The refund is the canceller's own record of what the start took. A game without one would
            // end the craft and lose the paying player's materials, so it leaves the craft running and asks
            // the payer's game to take them back first. Only a lease that settlement granted for this very
            // job lets the cancel through on such a game.
            if (cancelsRunningCraft && CancelWouldStrandMaterials(craft, out bool judged) &&
                !HoldsSettlementLease(craft))
            {
                if (!judged) LogForeignCancelRefused(craft, target);
                else BeginForeignCancel(craft, target, resumeAfterGrant,
                    returnsGratitude ? CraftSettlementCodec.FlagReturnsGratitude : (byte)0);
                return false;
            }

            long uniqueId = craft.wgo.unique_id;
            if (IsHost)
            {
                // Phase A SAVECUT (option A): while the item hold is on, the host's own cancel is refused as busy and
                // changes nothing.
                if (SaveCutItemHold.IsHolding)
                {
                    LogStationBusy(craft, LocalSteamId, target);
                    return false;
                }
                ExpireRemoteLease(uniqueId, Time.realtimeSinceStartup);
                if (!target.IsCurrent()) return false;
                if (remoteCraftAuthority.TryGetValue(uniqueId, out ulong owner))
                {
                    LogStationBusy(craft, owner, target);
                    return false;
                }
                // A client's item-boundary hold refuses the host's own cancel
                // as it refuses the host's own start and every other client's
                // request, a client's cancel included.
                if (TryGetItemBoundaryHold(target, Time.realtimeSinceStartup, out ReleasedRemoteLease hold))
                {
                    LogStationBusy(craft, hold.OwnerSteamId, target);
                    return false;
                }
                return true;
            }

            float now = Time.realtimeSinceStartup;
            if (locallyOwnedCrafts.Contains(uniqueId))
            {
                if (clientStationLeases.TryGetValue(uniqueId, out ClientLease lease) && now < lease.ExpiresAt)
                    return true;
                RetireStaleClientStationOwnership(uniqueId, now);
                if (!target.IsCurrent()) return false;
            }
            if (resumeAfterGrant == null)
            {
                LogCancelRefused(craft, target);
                return false;
            }

            // Phase B: a client without the station asks the host for it, as a
            // start does, and the action runs on its next frame after the grant.
            // Another player's hold refuses the request with the in-use line. It
            // never acts at once: across the client's own item boundary the
            // start gate also lets it through in its short release grace, which
            // is not a hold.
            StationLeaseDisposition asked = PrepareStationLease(craft, craft.current_craft);
            if (asked != StationLeaseDisposition.Blocked)
                RequestStationLease(craft, craft.current_craft,
                    () => DeferStationAction(craft, resumeAfterGrant, target),
                    cancelsRunningCraft ? LeaseIntentCancel : LeaseIntentWork);
            // A cancel pressed while the station is in use said so when the decision arrived, and one
            // pressed while an earlier request waits is answered by that request; only a station
            // that was never ready needs its own line.
            else if (lastStationBlock == StationBlock.NotReady) ReportStationNotReady(craft);
            return false;
        }

        internal CancelDialogDisposition PrepareStationCancelDialog(
            CraftComponent craft,
            Action onConfirmed,
            out Action confirmation)
        {
            confirmation = null;
            if (!IsSyncEnabled || !IsOnline || isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion ||
                GlobalRemoteApplyActive || craft == null || !ShouldArbitrateStation(craft, craft.current_craft))
                return CancelDialogDisposition.RunNative;

            // Phase A (A13e): a craft whose materials another player's game holds still opens the dialog; its
            // confirmation starts the settlement and the cancel waits for the host's verdict.
            bool foreign = CancelWouldStrandMaterials(craft, out bool judged) && judged &&
                !HoldsSettlementLease(craft);
            if ((!foreign && !MayCancelStationWork(craft)) || !TryCaptureCraftEventTarget(craft, out CraftEventTarget target) ||
                !target.IsCurrent() || craft.craft_queue == null || craft.current_craft == null || !craft.is_crafting)
                return CancelDialogDisposition.Refused;
            if (foreign && !judged) return CancelDialogDisposition.Refused;

            ClientLease lease = null;
            if (foreign) { }
            else if (IsHost)
            {
                ExpireRemoteLease(target.UniqueId, Time.realtimeSinceStartup);
                if (!target.IsCurrent()) return CancelDialogDisposition.Refused;
                if (remoteCraftAuthority.TryGetValue(target.UniqueId, out ulong owner))
                {
                    LogStationBusy(craft, owner, target);
                    return CancelDialogDisposition.Refused;
                }
            }
            else if (!clientStationLeases.TryGetValue(target.UniqueId, out lease) ||
                     Time.realtimeSinceStartup >= lease.ExpiresAt || !locallyOwnedCrafts.Contains(target.UniqueId))
            {
                RetireStaleClientStationOwnership(target.UniqueId, Time.realtimeSinceStartup);
                if (target.IsCurrent()) LogCancelRefused(craft, target);
                return CancelDialogDisposition.Refused;
            }

            var entries = new CraftComponent.CraftQueueItem[craft.craft_queue.Count];
            craft.craft_queue.CopyTo(entries);
            if (!target.IsCurrent()) return CancelDialogDisposition.Refused;
            var proof = new StationCancelDialogProof
            {
                Target = target,
                Craft = craft,
                Recipe = craft.current_craft,
                RecipeId = craft.current_craft.id,
                Amount = craft.craft_amount,
                WasCrafting = craft.is_crafting,
                Queue = craft.craft_queue,
                QueueEntries = entries,
                Continuation = onConfirmed,
                Session = target.Context.Session,
                Lease = lease,
                LeaseRevision = lease?.Revision ?? 0U,
                Host = IsHost,
                Foreign = foreign
            };
            if (foreign ? !AuthorizeStationCancelDialogState(proof, () => true)
                        : !IsCurrentStationCancelDialog(proof, checkAuthority: true))
                return CancelDialogDisposition.Refused;
            confirmation = () => ConfirmStationCancelDialog(proof);
            return CancelDialogDisposition.Replace;
        }

        private void ConfirmStationCancelDialog(StationCancelDialogProof proof)
        {
            if (proof != null && proof.Foreign && proof.Craft != null && !HoldsSettlementLease(proof.Craft))
            {
                ConfirmForeignStationCancelDialog(proof);
                return;
            }
            if (!IsCurrentStationCancelDialog(proof, checkAuthority: true))
            {
                if (proof?.Target != null && AuthorizeStationCancelDialogTarget(proof))
                    LogCancelRefused(proof.Craft, proof.Target);
                CraftGUI.RestoreFocusAfterDialogWindow();
                return;
            }

            // The record of the craft's materials may have been replaced while the dialog was open; the
            // queue clear below must not run without its cancel.
            if (!MayRunCancelSteps(proof.Craft))
            {
                CraftGUI.RestoreFocusAfterDialogWindow();
                return;
            }

            proof.Queue.Clear();
            proof.Craft.Cancel();
            if (!IsCurrentStationCancelDialog(proof, checkAuthority: false))
            {
                CraftGUI.RestoreFocusAfterDialogWindow();
                return;
            }
            proof.Continuation();
            CraftGUI.RestoreFocusAfterDialogWindow();
        }

        private bool IsCurrentStationCancelDialog(StationCancelDialogProof proof, bool checkAuthority)
        {
            if (!AuthorizeStationCancelDialogTarget(proof)) return false;
            if (!checkAuthority) return true;
            if (!IsStationCancelDialogStateCurrent(proof)) return false;

            if (proof.Host)
            {
                ExpireRemoteLease(proof.Target.UniqueId, Time.realtimeSinceStartup);
                return AuthorizeStationCancelDialogState(proof,
                    () => !remoteCraftAuthority.ContainsKey(proof.Target.UniqueId));
            }

            if (clientStationLeases.TryGetValue(proof.Target.UniqueId, out ClientLease current) &&
                ReferenceEquals(current, proof.Lease) && current.Revision == proof.LeaseRevision &&
                locallyOwnedCrafts.Contains(proof.Target.UniqueId) && Time.realtimeSinceStartup < current.ExpiresAt)
                return AuthorizeStationCancelDialogState(proof, () =>
                    clientStationLeases.TryGetValue(proof.Target.UniqueId, out ClientLease latest) &&
                    ReferenceEquals(latest, proof.Lease) && latest.Revision == proof.LeaseRevision &&
                    locallyOwnedCrafts.Contains(proof.Target.UniqueId) && Time.realtimeSinceStartup < latest.ExpiresAt);
            RetireStaleClientStationOwnership(proof.Target.UniqueId, Time.realtimeSinceStartup);
            return false;
        }

        private bool IsStationCancelDialogStateCurrent(StationCancelDialogProof proof)
        {
            if (proof == null || proof.Target == null || proof.Craft == null || proof.Queue == null ||
                !ReferenceEquals(proof.Target.Context.Receiver, this) ||
                !ReferenceEquals(proof.Session, proof.Target.Context.Session) || !proof.Target.IsCurrent() ||
                !ReferenceEquals(proof.Target.Craft, proof.Craft) ||
                !ReferenceEquals(proof.Craft.current_craft, proof.Recipe) || proof.Craft.current_craft?.id != proof.RecipeId ||
                proof.Craft.craft_amount != proof.Amount || proof.Craft.is_crafting != proof.WasCrafting ||
                !ReferenceEquals(proof.Craft.craft_queue, proof.Queue) || proof.Queue.Count != proof.QueueEntries.Length)
                return false;
            for (int i = 0; i < proof.QueueEntries.Length; i++)
                if (!ReferenceEquals(proof.Queue[i], proof.QueueEntries[i])) return false;
            return true;
        }

        private bool AuthorizeStationCancelDialogState(StationCancelDialogProof proof, Func<bool> authorityProof)
        {
            if (!IsStationCancelDialogStateCurrent(proof)) return false;
            Func<bool> fullProof = () => IsStationCancelDialogStateCurrent(proof) && authorityProof();
            return proof.Target.Context.Authorize(fullProof, outgoing: true) && fullProof();
        }

        private bool AuthorizeStationCancelDialogTarget(StationCancelDialogProof proof)
        {
            if (proof == null || proof.Target == null || proof.Craft == null ||
                !ReferenceEquals(proof.Target.Context.Receiver, this) ||
                !ReferenceEquals(proof.Session, proof.Target.Context.Session))
                return false;
            Func<bool> currentTarget = () => ReferenceEquals(proof.Target.Context.Receiver, this) &&
                ReferenceEquals(proof.Session, proof.Target.Context.Session) &&
                ReferenceEquals(proof.Target.Craft, proof.Craft) && proof.Target.IsCurrent();
            return currentTarget() && proof.Target.Context.Authorize(currentTarget, outgoing: true) && currentTarget();
        }

        private void RetireStaleClientStationOwnership(long uniqueId, float now)
        {
            if (uniqueId <= 0L) return;
            if (clientStationLeases.TryGetValue(uniqueId, out ClientLease lease) && now < lease.ExpiresAt) return;
            if (!locallyOwnedCrafts.Contains(uniqueId) && lease == null) return;

            locallyOwnedCrafts.Remove(uniqueId);
            clientStationLeases.Remove(uniqueId);
            localAuthorityReleaseAt.Remove(uniqueId);
            if (pendingCraftWorkReleases.TryGetValue(uniqueId, out PendingCraftWorkRelease pending) &&
                (!clientStationLeases.TryGetValue(uniqueId, out ClientLease current) ||
                 !ReferenceEquals(current, pending.Lease)))
                CancelPendingCraftWorkRelease(uniqueId);
        }

        /// <summary>
        /// Hand back a station a client took only for one cancel or delete, the
        /// same way a stopped holder does: the station's state first, then the
        /// release, for a running or an idle station alike. A craft whose end
        /// already handed the station back, or keeps a terminal hand-back
        /// pending, is left as it is.
        /// </summary>
        internal void HandBackStation(CraftComponent craft)
        {
            if (IsHost || craft?.wgo == null || !locallyOwnedCrafts.Contains(craft.wgo.unique_id))
                return;
            NotifyLocalCraftWorkStopped(craft);
        }

        internal void RequestStationLease(
            CraftComponent craft,
            CraftDefinition intendedCraft,
            Action resumeAfterGrant,
            byte intent = LeaseIntentWork)
        {
            if (resumeAfterGrant == null || !TryCaptureCraftEventTarget(craft, out var target))
                return;

            long uniqueId = craft.wgo.unique_id;
            if (pendingLeaseRequests.ContainsKey(uniqueId))
                return;

            if (!target.Context.Sequences.AuthorityIds.TryAllocateRequest(out uint requestId))
            {
                WarnCraftSnapshot("Craft lease request identity limit reached; reload the campaign before requesting more work.");
                if (target.IsCurrent())
                    ShowStationRefusal(
                        "Craft request limit reached. Reload the campaign before starting more workstation work.",
                        "Limit reached");
                return;
            }
            pendingLeaseRequests[uniqueId] = new PendingLeaseRequest
            {
                RequestId = requestId,
                SentAt = Time.realtimeSinceStartup,
                Craft = craft,
                Resume = resumeAfterGrant,
                Target = target,
                Intent = intent
            };
            CapturePendingAutopsyWork(pendingLeaseRequests[uniqueId]);
            if (!SendLeaseRoute(craft, intendedCraft, requestId, target, intent, pendingLeaseRequests[uniqueId]) &&
                target.IsCurrent())
            {
                // The start was held back for this answer and the request could not
                // leave: nothing was spent and nothing will resume, so say so.
                pendingLeaseRequests.Remove(uniqueId);
                TryShowStationRefusal(uniqueId,
                    "The host could not be reached for that workstation. Nothing was spent; try again.",
                    "Can't reach host");
            }
        }

        /// <summary>
        /// Host: called by this tool invocation's Harmony finalizer. When this
        /// invocation's prefix took the station for the host's own player and the
        /// tool did not start on it (no energy, no tool, nothing to work), no
        /// work is in progress on this game and nothing would hand the station
        /// back. Such a call did no work at the station and published nothing,
        /// so the take is undone exactly: the station's ownership, release
        /// grace, item-boundary hold and a client's release record are as they
        /// were, and nothing is sent. A tool that started on it keeps it, and
        /// its stop hands it back as usual; a terminal End inside the call
        /// hands it back through its own pending release.
        /// </summary>
        internal void SettleHostWorkFrame(
            HostWorkFrameToken frame,
            WorldGameObject toolTarget,
            bool toolInUse)
        {
            if (frame == null || !IsHost || !(frame.Target is CraftEventTarget target))
                return;
            long uniqueId = target.UniqueId;
            if (!activeHostWorkFrames.TryGetValue(uniqueId, out HostWorkFrameToken active) ||
                !ReferenceEquals(active, frame)) return;
            activeHostWorkFrames.Remove(uniqueId);
            if (!target.IsCurrent() || !locallyOwnedCrafts.Contains(uniqueId) ||
                pendingCraftWorkReleases.ContainsKey(uniqueId) ||
                (toolInUse && toolTarget != null && ReferenceEquals(toolTarget, target.Wgo)))
                return;

            if (frame.HadOwner) locallyOwnedCrafts.Add(uniqueId);
            else locallyOwnedCrafts.Remove(uniqueId);
            if (frame.HadGrace) localAuthorityReleaseAt[uniqueId] = frame.Grace;
            else localAuthorityReleaseAt.Remove(uniqueId);
            if (frame.HadReleased && frame.Released is ReleasedRemoteLease released)
                recentlyReleasedRemoteLeases[uniqueId] = released;
            else recentlyReleasedRemoteLeases.Remove(uniqueId);
            if (frame.HadBoundary && frame.Boundary is ItemBoundaryRelease boundary)
                hostItemBoundaries[uniqueId] = boundary;
            else hostItemBoundaries.Remove(uniqueId);
        }

        private HostWorkFrameToken CaptureHostWorkFrame(CraftEventTarget target, long uniqueId)
        {
            var frame = new HostWorkFrameToken { Target = target, HadOwner = locallyOwnedCrafts.Contains(uniqueId) };
            frame.HadGrace = localAuthorityReleaseAt.TryGetValue(uniqueId, out float grace);
            if (frame.HadGrace) frame.Grace = grace;
            frame.HadReleased = recentlyReleasedRemoteLeases.TryGetValue(uniqueId, out ReleasedRemoteLease released);
            if (frame.HadReleased) frame.Released = released;
            frame.HadBoundary = hostItemBoundaries.TryGetValue(uniqueId, out ItemBoundaryRelease boundary);
            if (frame.HadBoundary) frame.Boundary = boundary;
            return frame;
        }

        private void RegisterHostWorkFrame(long uniqueId, HostWorkFrameToken frame) =>
            activeHostWorkFrames[uniqueId] = frame;

        // A start notice for the station makes its work the host's own start,
        // which the frame must not undo. The game's queued start at the top of
        // the tool's call needs an idle station, so it cannot follow the take; a
        // queued start inside the call's End forgets the frame while the tool
        // goes on. The exact craft check leaves another station's token alone.
        private void ForgetHostWorkFrame(CraftComponent craft)
        {
            if (craft == null || activeHostWorkFrames.Count == 0) return;
            long uniqueId = craft.wgo?.unique_id ?? 0L;
            if (activeHostWorkFrames.TryGetValue(uniqueId, out HostWorkFrameToken frame) &&
                frame.Target is CraftEventTarget target && ReferenceEquals(target.Craft, craft))
                activeHostWorkFrames.Remove(uniqueId);
        }

        /// <summary>
        /// Release a work-continuation lease that arrived after the local player
        /// stopped holding the work action or moved to a different target.
        /// </summary>
        internal void ReleaseUnusedStationLease(CraftComponent craft)
        {
            if (!TryCaptureCraftEventTarget(craft, out var target))
                return;

            long uniqueId = craft.wgo.unique_id;
            CancelPendingCraftWorkRelease(uniqueId);
            bool heldLease = locallyOwnedCrafts.Remove(uniqueId);
            heldLease |= clientStationLeases.Remove(uniqueId);
            localAuthorityReleaseAt.Remove(uniqueId);
            if (!heldLease)
                return;

            if (IsHost)
            {
                IncrementLeaseRevision(uniqueId);
                MarkCraftDirtyId(uniqueId);
                ForceNextSend = true;
            }
            else
            {
                SendAuthorityRelease(craft, target);
            }

            if (!target.IsCurrent()) return;

            CoopMod.Logger.LogDebug(
                $"{LogPrefix} Released unused station lease for {craft.wgo.obj_id} " +
                $"(uid={uniqueId})");
        }

        private void ReleaseCapturedStationLease(
            CraftComponent craft,
            CraftEventTarget target,
            ClientLease expectedLease)
        {
            if (IsHost || craft == null || target == null || expectedLease == null ||
                !IsDeferredTargetCurrent(craft, target) ||
                !clientStationLeases.TryGetValue(target.UniqueId, out ClientLease current) ||
                !ReferenceEquals(current, expectedLease) || current.Revision != expectedLease.Revision)
                return;

            if (!IsAuthorizedDeferredStationTarget(craft, target) ||
                !clientStationLeases.TryGetValue(target.UniqueId, out current) ||
                !ReferenceEquals(current, expectedLease) || current.Revision != expectedLease.Revision)
                return;

            float now = Time.realtimeSinceStartup;
            if (now >= current.ExpiresAt)
            {
                RetireStaleClientStationOwnership(target.UniqueId, now);
                return;
            }

            long uniqueId = target.UniqueId;
            CancelPendingCraftWorkRelease(uniqueId);
            locallyOwnedCrafts.Remove(uniqueId);
            clientStationLeases.Remove(uniqueId);
            localAuthorityReleaseAt.Remove(uniqueId);
            SendAuthorityRelease(craft, target);
            if (target.IsCurrent())
                CoopMod.Logger.LogDebug(
                    $"{LogPrefix} Released unused station lease for {craft.wgo.obj_id} (uid={uniqueId})");
        }

        internal void NotifyLocalCraftStartFailed(CraftComponent craft)
        {
            if (SuppressCleanupDuringLocalCraftEnd(craft)) return;
            if (!TryCaptureCraftEventTarget(craft, out var target) || craft.is_crafting)
                return;

            long uniqueId = craft.wgo.unique_id;
            CancelPendingCraftWorkRelease(uniqueId);
            bool heldLease = locallyOwnedCrafts.Remove(uniqueId);
            heldLease |= clientStationLeases.Remove(uniqueId);
            if (!heldLease)
                return;
            if (!IsHost)
                SendAuthorityRelease(craft, target);
        }

        internal void NotifyLocalCraftStartFailed(
            CraftComponent craft, NativeStartCustody nativeStart)
        {
            if (nativeStart == null || !nativeStart.IsFailedContextAndJobCurrent(craft) ||
                SuppressCleanupDuringLocalCraftEnd(craft) ||
                !nativeStart.IsFailedContextAndJobCurrent(craft) ||
                !TryCaptureCraftEventTarget(craft, out var target) ||
                !ReferenceEquals(target.Wgo, nativeStart.Target?.Wgo) ||
                !ReferenceEquals(target.Context.Session, nativeStart.Context?.Session) ||
                craft.is_crafting || !nativeStart.IsFailedContextAndJobCurrent(craft) ||
                !nativeStart.IsOriginalLeaseCurrent())
                return;

            long uniqueId = nativeStart.UniqueId;
            if (!nativeStart.IsFailedContextAndJobCurrent(craft) ||
                !nativeStart.IsOriginalLeaseCurrent()) return;
            CancelPendingCraftWorkRelease(uniqueId);
            if (!nativeStart.IsFailedContextAndJobCurrent(craft) ||
                !nativeStart.IsOriginalLeaseCurrent()) return;

            bool heldLease = false;
            if (nativeStart.HadClientLease)
            {
                if (!clientStationLeases.TryGetValue(uniqueId, out ClientLease currentLease) ||
                    !ReferenceEquals(currentLease, nativeStart.ClientLease) ||
                    currentLease.Revision != nativeStart.ClientLeaseRevision) return;
                heldLease = clientStationLeases.Remove(uniqueId);
            }
            if (nativeStart.HadLocalOwnership)
            {
                if (!locallyOwnedCrafts.Contains(uniqueId)) return;
                locallyOwnedCrafts.Remove(uniqueId);
                heldLease = true;
            }
            localAuthorityReleaseAt.Remove(uniqueId);
            if (!heldLease || !nativeStart.IsFailedContextAndJobCurrent(craft)) return;
            if (!IsHost)
                SendAuthorityRelease(craft, target,
                    () => nativeStart.IsFailedContextAndJobCurrent(craft));
        }

        internal void OnPeerLeftLobby(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return;

            var released = new List<long>();
            foreach (var pair in remoteCraftAuthority)
            {
                if (pair.Value == peer.m_SteamID)
                    released.Add(pair.Key);
            }

            for (int i = 0; i < released.Count; i++)
            {
                long uniqueId = released[i];
                remoteCraftAuthority.Remove(uniqueId);
                remoteUnversionedCraftAuthority.Remove(uniqueId);
                remoteCraftAuthorityExpiresAt.Remove(uniqueId);
                IncrementLeaseRevision(uniqueId);
                MarkCraftDirtyId(uniqueId);
            }

            if (released.Count > 0)
                ForceNextSend = true;

            // Release evidence is keyed by station but names its former owner.
            // It must not let the same Steam ID's next incarnation complete the
            // departed one's work inside the grace window. The table belongs to
            // this receiver alone, so a detached receiver may drop its own.
            released.Clear();
            foreach (var pair in recentlyReleasedRemoteLeases)
            {
                if (pair.Value != null && pair.Value.OwnerSteamId == peer.m_SteamID)
                    released.Add(pair.Key);
            }

            for (int i = 0; i < released.Count; i++)
                recentlyReleasedRemoteLeases.Remove(released[i]);

            // The retained sequence state is shared by every receiver of this
            // application tuple. Only the current receiver may retire the
            // departed sender's fences; a replaced one unwinding late must not
            // reopen them for traffic the current receiver already consumed.
            var sequences = craftSequenceMirror;
            if (ReferenceEquals(Instance, this) && sequences != null &&
                ReferenceEquals(sequences, retainedCraftSequences))
                sequences.ForgetPeer(peer.m_SteamID);

            // Phase A (A13e): the departed peer's jobs lose their payer and its frame budget is dropped. A settlement
            // that waited for it is refused by the next settlement tick, which sees the peer is gone.
            ForgetSettlementsOf(peer.m_SteamID);
            SteamP2PManager.Instance?.ForgetCraftSettlementSender(peer.m_SteamID);
        }

        // The lease request as the host command route carries it (decision AK). One intent is minted per press, here,
        // where the request is made: a retry of this request reuses its bytes and intent through the sender, and a
        // new press mints a new intent. The completion callback applies the answer to this pending request.
        private bool SendLeaseRoute(
            CraftComponent craft,
            CraftDefinition intendedCraft,
            uint requestId,
            CraftEventTarget target,
            byte intent,
            PendingLeaseRequest pending)
        {
            if (!target.IsCurrent()) return false;
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null) return false;

            WorldGameObject wgo = craft.wgo;
            Vector3 position = wgo.transform.position;
            var request = new CraftLeaseRequest
            {
                UniqueId = wgo.unique_id,
                ObjId = wgo.obj_id ?? string.Empty,
                PosX = position.x,
                PosY = position.y,
                PosZ = position.z,
                CraftId = intendedCraft?.id ?? string.Empty,
                Intent = intent
            };
            if (!CraftLeaseCommandHandler.TryEncodePayload(request, out byte[] payload) ||
                !CraftLeaseCommandHandler.TryDeriveTrigger(payload, out ActorOperationTriggerIdentity trigger))
                return false;

            long uniqueId = wgo.unique_id;
            byte[] intentId = Guid.NewGuid().ToByteArray();
            if (!sender.TrySend(trigger, payload, intentId, SteamP2PManager.HostCommandNowTicks(),
                    outcome => ApplyLeaseRouteOutcome(uniqueId, requestId, pending, outcome),
                    out byte[] message, out HostCommandClientFailure _))
                return false;

            transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
            return target.IsCurrent();
        }

        private static void WriteStationIdentity(BinaryWriter writer, CraftComponent craft)
        {
            WorldGameObject wgo = craft.wgo;
            writer.Write(wgo.unique_id);
            writer.Write(wgo.obj_id ?? string.Empty);
            writer.Write(wgo.custom_tag ?? string.Empty);
            Vector3 position = wgo.transform.position;
            writer.Write(position.x);
            writer.Write(position.y);
            writer.Write(position.z);
        }

        internal void MarkDirty(long uniqueId)
        {
            if (!IsSyncEnabled ||
                !IsOnline ||
                isApplyingRemoteCraftState)
            {
                return;
            }
            WorldGameObject wgo =
                WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
            if (IsDynamicMobCraft(wgo?.components?.craft))
                return;

            MarkCraftDirtyId(uniqueId);
            base.MarkDirty();
        }

        internal void NotifyLocalCraftStarted(CraftComponent craft)
        {
            NotifyLocalCraftStarted(craft, null);
        }

        internal void NotifyLocalCraftStarted(
            CraftComponent craft, NativeStartCustody nativeStart)
        {
            // Phase A WP-6 stage 2 (ii): the start prefix is taken here, once, whatever this call does next.
            PayerStartPrefix startPrefix = TakePayerStartPrefix(craft);
            bool BeforeRecordIsCurrent() => nativeStart == null ||
                nativeStart.IsCommittedInvocationCurrent(craft);
            bool JobIsCurrent() => nativeStart == null ||
                nativeStart.IsCommittedJobCurrent(craft);

            if (!BeforeRecordIsCurrent()) return;
            ForgetHostWorkFrame(craft);
            if (!BeforeRecordIsCurrent()) return;
            if (craft != null) InvalidateNativeCraftCompletions(craft);
            if (!BeforeRecordIsCurrent()) return;
            InvalidateLocalCraftEnd(craft);
            if (!BeforeRecordIsCurrent()) return;
            RevokeReleasedCraftCompletionForLocalStart(craft);
            if (!BeforeRecordIsCurrent()) return;
            if (!isApplyingRemoteCraftState && !isApplyingRemoteCraftCompletion && !GlobalRemoteApplyActive)
                CancelPendingCraftWorkReleaseForNative(craft);
            if (!BeforeRecordIsCurrent()) return;
            if (!IsSyncEnabled ||
                !IsOnline ||
                isApplyingRemoteCraftState ||
                !TryCaptureCraftEventTarget(craft, out var target) ||
                !craft.is_crafting ||
                craft.current_craft == null)
                return;
            if (nativeStart != null &&
                (!ReferenceEquals(target.Wgo, nativeStart.Target?.Wgo) ||
                 !ReferenceEquals(target.Context.Session, nativeStart.Context?.Session) ||
                 !BeforeRecordIsCurrent())) return;
            if (IsDynamicMobCraft(craft) || !target.IsCurrent())
                return;

            long uniqueId = nativeStart?.UniqueId ?? craft.wgo.unique_id;
            if (!BeforeRecordIsCurrent()) return;
            locallyCompletedOperations.Remove(uniqueId);
            if (IsHost)
            {
                ExpireRemoteLease(uniqueId, Time.realtimeSinceStartup);
                if (!target.IsCurrent() || !BeforeRecordIsCurrent()) return;
                if (remoteCraftAuthority.TryGetValue(uniqueId, out ulong owner))
                {
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Refused to replace remote station owner {owner} " +
                        $"after a local craft start on {craft.wgo.obj_id} (uid={uniqueId})");
                    return;
                }
            }

            if (!BeforeRecordIsCurrent()) return;
            locallyOwnedCrafts.Add(uniqueId);
            localAuthorityReleaseAt.Remove(uniqueId);
            if (IsHost) recentlyReleasedRemoteLeases.Remove(uniqueId);
            if (!IsHost && clientStationLeases.TryGetValue(uniqueId, out ClientLease lease))
            {
                lease.ExpiresAt = Time.realtimeSinceStartup + StationLeaseSeconds;
            }
            RecordLocalStart(craft, uniqueId, nativeStart, nativeStart == null
                ? null : (Func<bool>)(() => BeforeRecordIsCurrent()));
            if (!JobIsCurrent()) return;
            MarkCraftDirtyId(uniqueId);
            if (!JobIsCurrent()) return;
            ForceNextSend = true;

            if (!IsHost)
            {
                // The claim and snapshot share the ordered reliable lane. Sending
                // both at craft selection time lets an idle host table learn the
                // selected operation before the player begins the work animation.
                SendAuthorityClaim(craft, isWorkContinuation: false, target: target, prefix: startPrefix);
                if (!target.IsCurrent() || !JobIsCurrent()) return;
                if (HasAutonomousProduction(craft))
                {
                    // Selection/material spending belongs to the initiating player;
                    // the ordered snapshot then release hands autonomous production
                    // to the host. A replica must never finish the recipe itself.
                    BeginPausedCraftWorkRelease(craft, target);
                    return;
                }
                if (!JobIsCurrent()) return;
                SendLocalSnapshot(force: true);
            }

            if (!target.IsCurrent() || !JobIsCurrent()) return;

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Local peer owns active craft '{craft.current_craft?.id ?? string.Empty}' " +
                $"on {craft.wgo.obj_id} (uid={uniqueId})");
        }

        internal void NotifyLocalCraftWorkStarted(CraftComponent craft)
        {
            ForgetHostWorkFrame(craft);
            if (craft != null) InvalidateNativeCraftCompletions(craft);
            InvalidateLocalCraftEnd(craft);
            RevokeReleasedCraftCompletionForLocalStart(craft);
            if (!isApplyingRemoteCraftState && !isApplyingRemoteCraftCompletion && !GlobalRemoteApplyActive)
                CancelPendingCraftWorkReleaseForNative(craft);
            if (!IsSyncEnabled ||
                !IsOnline ||
                isApplyingRemoteCraftState ||
                !TryCaptureCraftEventTarget(craft, out var target) ||
                !craft.is_crafting ||
                craft.current_craft == null)
            {
                return;
            }

            long uniqueId = craft.wgo.unique_id;
            if (IsHost)
            {
                ExpireRemoteLease(uniqueId, Time.realtimeSinceStartup);
                if (!target.IsCurrent()) return;
                if (remoteCraftAuthority.TryGetValue(uniqueId, out ulong owner))
                {
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Refused to replace active remote worker {owner} " +
                        $"on {craft.wgo.obj_id} (uid={uniqueId})");
                    return;
                }
            }
            else if (!MayTakeLocalStationWork(craft, target, uniqueId))
            {
                return;
            }

            locallyOwnedCrafts.Add(uniqueId);
            localAuthorityReleaseAt.Remove(uniqueId);
            if (IsHost) recentlyReleasedRemoteLeases.Remove(uniqueId);
            if (!IsHost && clientStationLeases.TryGetValue(uniqueId, out ClientLease lease))
            {
                lease.ExpiresAt = Time.realtimeSinceStartup + StationLeaseSeconds;
            }
            MarkCraftDirtyId(uniqueId);
            ForceNextSend = true;

            PreserveResumedAutopsyInventory(target);
            if (IsHost)
                return;

            SendAuthorityClaim(craft, isWorkContinuation: true, target: target);
            if (!target.IsCurrent()) return;
            SendLocalSnapshot(force: true);
        }

        private void SendAuthorityClaim(
            CraftComponent craft,
            bool isWorkContinuation,
            CraftEventTarget target = null,
            PayerStartPrefix prefix = null)
        {
            if ((target == null && !TryCaptureCraftEventTarget(craft, out target)) ||
                !target.IsCurrent() || craft.current_craft == null)
                return;

            long uniqueId = craft.wgo.unique_id;
            CraftDefinition definition = craft.current_craft;
            string craftId = definition.id ?? string.Empty;
            // Phase B STORY-03 (B3): a start mints one client operation id. A continuation names no start. If no id can be
            // minted, the start sends the revision-zero tail with id 0, the untouched shape the host still accepts.
            ulong operationId = 0UL;
            CraftPayerClaimShape tail = null;
            if (!isWorkContinuation && target.Context.Sequences.AuthorityIds.TryAllocateOperation(out operationId))
                tail = BuildStartClaimShape(craft, definition, uniqueId, prefix);
            else operationId = 0UL;
            // Phase B STORY-03 (B4): this game's completions of the start name its operation (see CraftSync.JobOperations.cs).
            if (!isWorkContinuation) RememberJobOperation(uniqueId, operationId, craftId);
            // Phase A WP-6 stage 2 (ii): a start names its item documents; any doubt sends none (the start is unaffected).
            tail = tail ?? CraftPayerClaimShape.None(ClaimAmountOf(craft));
            bool sent = SendCraftEvent(target.Context, SubAuthorityClaim, bw =>
            {
                WriteStationIdentity(bw, craft);
                bw.Write(craftId);
                bw.Write(isWorkContinuation);
                CraftEventCodec.WriteClaimTail(bw, tail.Revision, tail.DurabilityIndex, tail.Amount, operationId, tail.Documents);
                if (!target.IsCurrent() || !ReferenceEquals(craft.current_craft, definition) ||
                    (definition.id ?? string.Empty) != craftId)
                    throw new InvalidOperationException("Craft claim target changed during capture.");
            }, () => target.IsCurrent() && ReferenceEquals(craft.current_craft, definition) &&
                (definition.id ?? string.Empty) == craftId);
            if (!sent || !target.IsCurrent()) return;

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Claimed active craft work authority for " +
                $"{craft.wgo.obj_id} (uid={uniqueId})");
        }

        internal void NotifyLocalCraftEnded(CraftComponent craft, string endedRecipeId)
        {
            if (isApplyingRemoteCraftState || !TryCaptureCraftEventTarget(craft, out var target))
                return;

            long uniqueId = craft.wgo.unique_id;
            CancelPendingCraftWorkRelease(uniqueId);
            if (!locallyOwnedCrafts.Contains(uniqueId))
                return;

            PublishFinalOwnedState(uniqueId);
            if (!target.IsCurrent()) return;
            locallyOwnedCrafts.Remove(uniqueId);
            if (IsHost)
            {
                remoteCraftAuthority.Remove(uniqueId);
                remoteUnversionedCraftAuthority.Remove(uniqueId);
                remoteCraftAuthorityExpiresAt.Remove(uniqueId);
                IncrementLeaseRevision(uniqueId);
            }
            else
            {
                clientStationLeases.Remove(uniqueId);
                SendAuthorityRelease(craft, target);
            }

            if (!target.IsCurrent()) return;

            localAuthorityReleaseAt[uniqueId] =
                Time.realtimeSinceStartup + LocalAuthorityReleaseSeconds;
            RememberHostItemBoundary(craft, target, endedRecipeId);
            // A client: the station goes on crafting the recipe that just ended (an
            // amount above one or a queued item of that recipe): when the host
            // books this item it holds the station for this player's next
            // request. Remember until when, so that a stop before then can give
            // it up at once. The host holds nothing when another recipe comes
            // next, so nothing is remembered and the next work start asks.
            if (!IsHost && craft.is_crafting && craft.current_craft != null &&
                !string.IsNullOrEmpty(craft.current_craft.id) && craft.current_craft.id == endedRecipeId)
                itemBoundaryReleases[uniqueId] = new ItemBoundaryRelease
                {
                    ExpiresAt = Time.realtimeSinceStartup + ItemBoundaryHoldSeconds,
                    Target = target,
                    CraftId = craft.current_craft.id
                };
            else
                itemBoundaryReleases.Remove(uniqueId);
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Local craft authority released on {craft.wgo.obj_id} " +
                $"(uid={uniqueId}) after final state propagation");
        }

        /// <summary>
        /// Host: its own player's item End left the station while the same
        /// recipe goes on (an amount above one or a queued item of that
        /// recipe). Until the half-second release grace that End started is
        /// over, the host holds the station for its own player's next work
        /// frame, which takes it again, and refuses another player's request
        /// (HoldsOwnItemBoundary). Nothing is held when another recipe comes
        /// next, the station is left idle or the craft is automatic production
        /// (a furnace's craft or a gratitude job), which no player works. The
        /// hold never outlasts that grace: a host whose player stopped frees
        /// the station when it is over.
        /// </summary>
        private void RememberHostItemBoundary(CraftComponent craft, CraftEventTarget target, string endedRecipeId)
        {
            long uniqueId = target.UniqueId;
            if (!IsHost || HasAutonomousProduction(craft) ||
                !localAuthorityReleaseAt.TryGetValue(uniqueId, out float releaseAt) ||
                !IsCraftingRecipe(craft, endedRecipeId))
            {
                hostItemBoundaries.Remove(uniqueId);
                return;
            }
            hostItemBoundaries[uniqueId] = new ItemBoundaryRelease
            {
                ExpiresAt = releaseAt,
                Target = target,
                CraftId = endedRecipeId
            };
        }

        /// <summary>
        /// Host: whether its own player is between two items at this station
        /// right now (RememberHostItemBoundary). The record must name this
        /// station, the release grace its End started must still be the
        /// station's grace and not over, and the station must still craft the
        /// ended recipe. A record that fails any of these is retired: a stop's
        /// release or a grant starts or ends the grace without it. A stop of
        /// the host's player since the End (<c>Stopped</c>) leaves the hold in
        /// place for the rest of the grace.
        /// </summary>
        private bool HoldsOwnItemBoundary(CraftEventTarget target, float now, out ItemBoundaryRelease boundary,
            bool retireStale = true)
        {
            long uniqueId = target?.UniqueId ?? 0L;
            if (!IsHost || uniqueId <= 0L ||
                !hostItemBoundaries.TryGetValue(uniqueId, out boundary))
            {
                boundary = null;
                return false;
            }
            bool held = boundary != null && boundary.Target != null && boundary.Target.NamesSameStation(target) &&
                localAuthorityReleaseAt.TryGetValue(uniqueId, out float releaseAt) &&
                releaseAt.Equals(boundary.ExpiresAt) && now < releaseAt &&
                IsCraftingRecipe(target.Craft, boundary.CraftId);
            if (held) return true;
            if (retireStale) hostItemBoundaries.Remove(uniqueId);
            boundary = null;
            return false;
        }

        internal void NotifyLocalCraftWorkStopped(CraftComponent craft)
        {
            if (SuppressCleanupDuringLocalCraftEnd(craft)) return;
            if (!IsSyncEnabled ||
                !IsOnline ||
                isApplyingRemoteCraftState ||
                !TryCaptureCraftEventTarget(craft, out var target))
            {
                return;
            }

            if (!IsHost && !locallyOwnedCrafts.Contains(target.UniqueId))
            {
                GiveUpItemBoundaryHold(craft, target);
                return;
            }

            // The host's own player stopped between two of its items: the
            // station stays held for the rest of that half second, but a later
            // work frame, whose tool may then never start, no longer takes the
            // station back. A new work start that does start takes it as usual.
            if (IsHost && !locallyOwnedCrafts.Contains(target.UniqueId))
            {
                if (hostItemBoundaries.TryGetValue(target.UniqueId, out ItemBoundaryRelease boundary) &&
                    boundary != null)
                    boundary.Stopped = true;
                return;
            }

            BeginPausedCraftWorkRelease(craft, target);
        }

        /// <summary>
        /// Client: this player stopped working a station that its game left at
        /// an item's End and does not hold again. The host may still hold the
        /// station for this player's next request, so tell it the station is
        /// free: a release from the holder of an item-boundary hold drops the
        /// hold. A request already on its way is answered first, so nothing is
        /// sent beside it: a grant is released unused, as the tool patch
        /// releases a grant that finds the work key up, and a refusal gives the
        /// hold up when it arrives.
        /// </summary>
        private void GiveUpItemBoundaryHold(CraftComponent craft, CraftEventTarget target)
        {
            long uniqueId = target.UniqueId;
            if (!TryGetCurrentItemBoundaryRelease(target.Wgo, craft, uniqueId, out ItemBoundaryRelease release) ||
                !ReferenceEquals(release.Target.Context.Session, target.Context.Session)) return;
            if (pendingLeaseRequests.ContainsKey(uniqueId))
            {
                release.Stopped = true;
                return;
            }
            itemBoundaryReleases.Remove(uniqueId);
            if (clientStationLeases.ContainsKey(uniqueId) || !target.IsCurrent()) return;
            if (!SendAuthorityRelease(craft, release.Target) || !target.IsCurrent()) return;
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Gave up the item-boundary hold on {craft.wgo.obj_id} (uid={uniqueId}) after work stopped");
        }

        // Client: this player left the station at an item's End and goes on
        // with the next item before it holds the station again. That progress
        // is its own work, which a snapshot from before it must not lower.
        private bool KeepsOwnLargerProgress(WorldGameObject wgo, CraftComponent craft, long uniqueId)
        {
            return TryGetCurrentItemBoundaryRelease(wgo, craft, uniqueId, out ItemBoundaryRelease release) &&
                !release.Stopped;
        }

        // A release is useful only for the captured station instance, its
        // component and recipe, in the session/world retained by its event
        // target. Invalid entries are retired before they can preserve progress
        // or be used to publish a stop against another operation.
        private bool TryGetCurrentItemBoundaryRelease(WorldGameObject wgo, CraftComponent craft,
            long uniqueId, out ItemBoundaryRelease release)
        {
            release = null;
            if (IsHost || uniqueId <= 0L || wgo == null || craft == null ||
                !itemBoundaryReleases.TryGetValue(uniqueId, out ItemBoundaryRelease candidate) || candidate == null)
                return false;
            if (Time.realtimeSinceStartup >= candidate.ExpiresAt ||
                candidate.Target == null || !candidate.Target.IsCurrent() ||
                candidate.Target.UniqueId != uniqueId || !ReferenceEquals(candidate.Target.Wgo, wgo) ||
                !ReferenceEquals(candidate.Target.Craft, craft) || wgo.unique_id != uniqueId ||
                string.IsNullOrEmpty(candidate.CraftId) || !craft.is_crafting || craft.current_craft == null ||
                craft.current_craft.id != candidate.CraftId)
            {
                itemBoundaryReleases.Remove(uniqueId);
                return false;
            }
            release = candidate;
            return true;
        }

        private void RetireItemBoundaryReleaseIfOperationChanged(WorldGameObject wgo, CraftComponent craft)
        {
            if (wgo == null || wgo.unique_id <= 0L ||
                !itemBoundaryReleases.ContainsKey(wgo.unique_id))
                return;
            TryGetCurrentItemBoundaryRelease(wgo, craft, wgo.unique_id, out _);
        }

        private void PruneExpiredItemBoundaryReleases(float now)
        {
            PruneExpiredBoundaries(itemBoundaryReleases, now);
            PruneExpiredBoundaries(hostItemBoundaries, now);
        }

        private void PruneExpiredBoundaries(Dictionary<long, ItemBoundaryRelease> boundaries, float now)
        {
            expiredItemBoundaryReleaseIds.Clear();
            foreach (var pair in boundaries)
                if (pair.Value == null || now >= pair.Value.ExpiresAt)
                    expiredItemBoundaryReleaseIds.Add(pair.Key);
            for (int i = 0; i < expiredItemBoundaryReleaseIds.Count; i++)
                boundaries.Remove(expiredItemBoundaryReleaseIds[i]);
            expiredItemBoundaryReleaseIds.Clear();
        }

        // Whether validated state for the running operation keeps this
        // game's larger progress. Shared work (graves, removal and hidden
        // recipes) takes no lease: several players add to it at once, and
        // every game keeps its largest progress, as the work indicator's
        // record does, so a slower player's snapshot cannot undo another
        // player's work there. Item boundaries only matter at leased
        // stations, where only a client's own work after an End keeps it.
        private bool KeepsLargerProgress(CraftComponent craft, long uniqueId, WorldGameObject wgo) =>
            (craft != null && !IsExclusiveStationWork(craft, craft.current_craft)) ||
            KeepsOwnLargerProgress(wgo, craft, uniqueId);

        private void PublishFinalOwnedState(long uniqueId)
        {
            MarkCraftDirtyId(uniqueId);
            ForceNextSend = true;
            SendLocalSnapshot(force: true);
        }

        private bool SendAuthorityRelease(CraftComponent craft, CraftEventTarget target = null, Func<bool> extraProof = null)
        {
            if ((target == null && !TryCaptureCraftEventTarget(craft, out target)) || !target.IsCurrent() ||
                (extraProof != null && !extraProof())) return false;
            CraftDefinition definition = craft.current_craft;
            string craftId = definition?.id ?? string.Empty;
            return SendCraftEvent(target.Context, SubAuthorityRelease, bw =>
            {
                WriteStationIdentity(bw, craft);
                bw.Write(craftId);
                if (!target.IsCurrent() || !ReferenceEquals(craft.current_craft, definition) ||
                    (definition?.id ?? string.Empty) != craftId)
                    throw new InvalidOperationException("Craft release target changed during capture.");
            }, () => target.IsCurrent() && ReferenceEquals(craft.current_craft, definition) &&
                (definition?.id ?? string.Empty) == craftId && (extraProof == null || extraProof()));
        }

        internal LocalCraftCompletion CaptureLocalCraftCompletion(
            CraftComponent component)
        {
            if (!IsSyncEnabled ||
                !IsOnline ||
                IsHost ||
                isApplyingRemoteCraftCompletion ||
                isApplyingRemoteCraftState || GlobalRemoteApplyActive ||
                !TryCaptureCraftEventTarget(component, out var target) ||
                component.current_craft == null ||
                component.current_craft.is_auto ||
                string.IsNullOrEmpty(component.current_craft.id))
            {
                return null;
            }

            if (!CraftCompletionTransition.TryCapture(target, component.current_craft, out var transition)) return null;
            clientStationLeases.TryGetValue(
                component.wgo.unique_id,
                out ClientLease lease);
            return new LocalCraftCompletion
            {
                Context = target.Context,
                Target = target,
                Transition = transition,
                Craft = component.current_craft,
                CraftId = component.current_craft.id,
                LeaseRevision = lease?.Revision ?? 0U,
                UniqueId = component.wgo.unique_id,
                ObjId = component.wgo.obj_id ?? string.Empty,
                CustomTag = component.wgo.custom_tag ?? string.Empty,
                Position = component.wgo.transform.position,
                OperationId = JobOperationOf(component.wgo.unique_id, component.current_craft.id)
            };
        }

        internal void NotifyLocalCraftFinished(
            CraftComponent component,
            LocalCraftCompletion completion)
        {
            if (completion == null || completion.Consumed) return;
            completion.Consumed = true;
            // ProcessFinishedCraft can return normally after merely pausing a
            // blocked worker. Its postfix alone is not evidence of completion.
            if (!HasNativeCraftCompletionEvidence(completion)) return;
            CraftSnapshotContext context = completion.Context as CraftSnapshotContext;
            CraftEventTarget target = completion.Target as CraftEventTarget;
            CraftCompletionTransition transition = completion.Transition as CraftCompletionTransition;
            CraftDefinition craft = completion?.Craft;
            if (!IsSyncEnabled ||
                !IsOnline ||
                IsHost ||
                isApplyingRemoteCraftCompletion ||
                isApplyingRemoteCraftState || GlobalRemoteApplyActive ||
                context == null || target == null || transition == null || !context.IsCurrent() ||
                !ReferenceEquals(component, target.Craft) || !transition.PrepareForCompletion() ||
                !HasNativeCraftCompletionEvidence(completion) ||
                !transition.IsCurrent(out bool changedIdentity) ||
                craft == null ||
                craft.id != completion.CraftId ||
                craft.is_auto ||
                string.IsNullOrEmpty(craft.id))
            {
                return;
            }

            CraftStateEntry finalState = null;
            try
            {
                // Lifecycle replication owns a replacement station's state.
                // Keep this event's outer identity bound to the old operation.
                if (!changedIdentity && component?.wgo != null && !component.wgo.is_removed)
                    finalState = CaptureEntry(component.wgo, component);
            }

            catch
            {
                // Replacement crafts can destroy their original station before
                // ProcessFinishedCraft returns. Their lifecycle sync owns the new
                // WGO; completion bookkeeping must still reach the host.
            }

            if (!HasNativeCraftCompletionEvidence(completion) || !context.IsCurrent() || !transition.IsCurrent(out _)) return;

            if (completion.UniqueId > 0L && finalState != null)
                locallyCompletedOperations[completion.UniqueId] = craft.id;

            // Phase B STORY-03 (B4): a completion of a lease names the operation of its job and the iteration of that job it finishes.
            // Without a known operation the host refuses it, so nothing is sent (the craft is finished here already).
            ulong operationId = completion.OperationId;
            ushort iteration = NextCompletionIteration(operationId);
            if (!CraftEventCodec.IsCompletionOperationShape(completion.LeaseRevision, operationId) || iteration == 0)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} The completion of '{craft.id}' (uid={completion.UniqueId}, revision={completion.LeaseRevision}) " +
                    "names no operation this game knows; it was not sent.");
                return;
            }
            bool sent = SendCraftEvent(context, SubCraftFinished, bw =>
            {
                WriteCompletionFields(bw, craft.id, completion.LeaseRevision, completion.UniqueId, completion.ObjId,
                    completion.CustomTag, completion.Position, finalState, operationId, iteration);
            }, () => HasNativeCraftCompletionEvidence(completion) && transition.IsCurrent(out _) && craft.id == completion.CraftId);
            // The craft already finished here; only the host's booking of it is at stake. A versioned
            // completion the transport refused, while the native evidence for it still holds, is sent
            // again (CraftSync.CompletionResend). One whose proof failed during the send is not.
            if (!sent && HasNativeCraftCompletionEvidence(completion) && context.IsCurrent() && transition.IsCurrent(out _))
                QueueCompletionResend(context, completion, finalState, operationId, iteration);
            if (sent)
            {
                lastContainerDeltaCompletion = completion;
                lastContainerDeltaIteration = iteration;
            }
            if (!sent || !HasNativeCraftCompletionEvidence(completion) || !context.IsCurrent()) return;

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Sent client craft completion: {craft.id}, " +
                $"uid={completion.UniqueId}, revision={completion.LeaseRevision}, " +
                $"has_final_state={finalState != null}" +
                (finalState != null
                    ? $", final_crafting={finalState.IsCrafting}, final_progress={finalState.Progress:F3}"
                    : string.Empty));
        }

        private static void WriteEntry(BinaryWriter bw, CraftStateEntry entry)
        {
            if (!CraftSnapshot.HasExactRuntimeTypes(entry) ||
                !CraftMessageCodec.EnsureWireFieldCoverage(SubCraftFinished))
                throw new InvalidOperationException("Craft snapshot record coverage is unavailable.");
            bw.Write(entry.UniqueId);
            bw.Write(entry.ObjId);
            bw.Write(entry.CustomTag);
            bw.Write(entry.PosX);
            bw.Write(entry.PosY);
            bw.Write(entry.PosZ);
            bw.Write(entry.Available);
            bw.Write(entry.IsCrafting);
            bw.Write(entry.CurrentCraftId);
            bw.Write(entry.CraftAmount);
            bw.Write(entry.Progress);
            bw.Write(entry.CurItemId);
            bw.Write(entry.CurItemDur);
            bw.Write(entry.DurItemId);
            bw.Write(entry.DurItemDur);
            bw.Write(entry.MultiqualityItemId);
            bw.Write(entry.HasMultiqualityResult);
            if (entry.HasMultiqualityResult)
            {
                bw.Write(entry.MultiqualityResultValueItems);
                bw.Write(entry.MultiqualityResultValuePerks);
                bw.Write(entry.MultiqualityResultValueDifficulty);
                bw.Write(entry.MultiqualityResultQp1);
                bw.Write(entry.MultiqualityResultQp2);
                bw.Write(entry.MultiqualityResultQp3);
            }
            bw.Write(entry.LastCraftId);
            bw.Write(entry.LastCraftId2);
            bw.Write(entry.CurLastCraftSlot);
            bw.Write(entry.IsGratitudeSpent);
            bw.Write(entry.IsCurrentCraftGratitude);
            bw.Write(entry.WorkerIsPaused);
            bw.Write(entry.OperationId);

            if (entry.Queue != null)
            {
                bw.Write((ushort)entry.Queue.Count);
                for (int i = 0; i < entry.Queue.Count; i++)
                {
                    bw.Write(entry.Queue[i].Id);
                    bw.Write(entry.Queue[i].N);
                    bw.Write(entry.Queue[i].Infinite);
                    bw.Write(entry.Queue[i].IsGratitudePointsCraft);
                }
            }
            else
            {
                bw.Write((ushort)0);
            }
            // Phase D d-craft4r: the body part parameter block the strict reader expects after the queue.
            var parameterKeys = entry.CurItemParamKeys ?? new List<string>(0);
            var parameterValues = entry.CurItemParamValues ?? new List<float>(0);
            if (!CraftBodyPartParameters.TryValidate(parameterKeys, parameterValues))
                throw new InvalidOperationException("Body part parameters are outside their bound.");
            bw.Write((ushort)parameterKeys.Count);
            for (int i = 0; i < parameterKeys.Count; i++)
            {
                bw.Write(parameterKeys[i]);
                bw.Write(parameterValues[i]);
            }
            // Phase A P1-02: the creation generation the strict reader expects after the parameter block.
            bw.Write(entry.SpawnIncarnation);
        }

        private void HandleLeaseRequest(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)
        {
            // The request frame is retired from play (decision 58): the host decides a request only on the route.
            RefuseLegacyLeaseFrame(senderID, "request");
        }

        // Notes FI, FL, FM (decision 111): the holder of a station's craft lease on the host, while the lease is live. It
        // reads the lease tables without writing them.
        internal bool TryReadRemoteCraftHolder(long uniqueId, float now, out ulong holder)
        {
            holder = 0UL;
            if (!IsHost || uniqueId <= 0L || !remoteCraftAuthority.TryGetValue(uniqueId, out holder) || holder == 0UL)
                return false;
            return !remoteCraftAuthorityExpiresAt.TryGetValue(uniqueId, out float expires) || expires > now;
        }

        // The host's decision of one station lease request on the route (decisions 58 and AK). It is the lane's own
        // decision with the lane's own writes, and it sends no frame: the route's answer carries the verdict and the
        // revision. The composition has already held and timed the request, so this runs with the item hold off, as
        // the lane's decision ran. It reads the station and decides it with the lane's gates and its revision allocator.
        // A station that does not resolve is Unresolved; a state the lane cannot read is Unreadable.
        internal CraftLeaseStationStatus TryDecideStationLeaseForRoute(
            ulong requesterSteamId,
            long uniqueId,
            string objId,
            float positionX,
            float positionY,
            float positionZ,
            string craftId,
            byte intent,
            out CraftLeaseVerdict verdict,
            out uint revision)
        {
            verdict = CraftLeaseVerdict.InvalidStation;
            revision = 0U;
            if (!IsHost || requesterSteamId == 0UL || uniqueId <= 0L) return CraftLeaseStationStatus.Unreadable;

            var identity = new CraftStateEntry
            {
                UniqueId = uniqueId,
                ObjId = objId ?? string.Empty,
                CustomTag = string.Empty,
                PosX = positionX,
                PosY = positionY,
                PosZ = positionZ
            };
            if (!TryCaptureLeaseReadContext(new CSteamID(requesterSteamId), out CraftSnapshotContext context))
                return CraftLeaseStationStatus.Unreadable;
            if (!TryResolveLeaseRequest(context, identity, craftId, out WorldGameObject wgo, out CraftComponent craft,
                    out CraftEventTarget target, out CraftDefinition requestedCraft))
                return CraftLeaseStationStatus.Unresolved;
            if (wgo == null || wgo.unique_id != uniqueId) return CraftLeaseStationStatus.Unresolved;
            if (!EventIsCurrent(context, target)) return CraftLeaseStationStatus.Unreadable;

            long canonicalId = wgo.unique_id;
            float now = Time.realtimeSinceStartup;
            ExpireRemoteLease(canonicalId, now);
            if (!EventIsCurrent(context, target)) return CraftLeaseStationStatus.Unreadable;

            bool validStation = ShouldArbitrateStation(craft, requestedCraft);
            if (!EventIsCurrent(context, target)) return CraftLeaseStationStatus.Unreadable;
            // The lane retires its two stale holds before it reads the facts. The gather below reads them
            // without retiring, so this is the only place a hold is removed on the way to the decision.
            RetireStaleLeaseHolds(canonicalId, target, now);
            CraftLeaseFacts facts = GatherLeaseFacts(requesterSteamId, intent, canonicalId, validStation, craft,
                target, now, false);
            verdict = CraftLeaseDecision.Decide(
                facts,
                (long id, out uint allocated) =>
                    context.Sequences.AuthorityIds.TryAllocateLease(id, out allocated),
                out revision);

            bool granted = verdict == CraftLeaseVerdict.Granted;
            if (granted)
            {
                locallyOwnedCrafts.Remove(canonicalId);
                localAuthorityReleaseAt.Remove(canonicalId);
                recentlyReleasedRemoteLeases.Remove(canonicalId);
                ForgetCraftRefreshTarget(wgo);
                remoteCraftAuthority[canonicalId] = requesterSteamId;
                remoteUnversionedCraftAuthority.Remove(canonicalId);
                remoteCraftAuthorityExpiresAt[canonicalId] = now + StationLeaseSeconds;
            }

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} {(granted ? "Granted" : "Rejected")} station lease on the route " +
                $"peer={requesterSteamId} obj='{objId}' uid={canonicalId} craft='{craftId}' revision={revision}" +
                $"{(granted ? string.Empty : " reason=" + LeaseVerdictReason(verdict))}");
            return CraftLeaseStationStatus.Decided;
        }

        // The facts one station lease request is decided on, read from this host's tables. It writes nothing and calls
        // no writer, and both lanes use it, so they gather the same facts by construction. The live lane calls it after
        // its own ExpireRemoteLease and after RetireStaleLeaseHolds, so every table it reads is the one the decision has
        // always read. The live reader (TryReadLeaseStationFacts) calls it with neither. There, sweepDue means that
        // ExpireRemoteLease would release this station's lease now, and each fact is then what that sweep leaves
        // behind, read without writing it (see the comment on `released` below).
        private CraftLeaseFacts GatherLeaseFacts(ulong sender, byte intent, long canonicalId, bool validStation,
            CraftComponent craft, CraftEventTarget target, float now, bool sweepDue)
        {
            bool tracked = canonicalId > 0L;
            ulong owner = 0UL;
            bool hasOwner = tracked && remoteCraftAuthority.TryGetValue(canonicalId, out owner);
            // ExpireRemoteLease releases an owner it finds, and then the station is dirty and unsent, whatever the
            // owner is. A recorded owner also leaves a release record with no item-boundary hold in it. An owner of zero
            // leaves the old record in place.
            bool released = sweepDue && hasOwner;
            bool releasedOwnerRecorded = released && owner != 0UL;
            bool remoteLease = hasOwner && !released;

            // Another client's item-boundary hold refuses the request; the holder's own request for its next item is
            // granted. It is read without retiring: a hold the live lane retires is absent from its tables, and the
            // answer here is the same (see RetireStaleLeaseHolds and ItemBoundaryHoldWouldRetire).
            bool releasedBusy = tracked && !releasedOwnerRecorded &&
                TryGetItemBoundaryHold(target, now, out ReleasedRemoteLease hold, retireStale: false) &&
                hold.OwnerSteamId != sender;
            bool releasedToSender;
            if (releasedOwnerRecorded)
            {
                releasedToSender = owner == sender;
            }
            else
            {
                bool retired = target != null && target.UniqueId == canonicalId && ItemBoundaryHoldWouldRetire(target, now);
                releasedToSender = !retired &&
                    recentlyReleasedRemoteLeases.TryGetValue(canonicalId, out ReleasedRemoteLease lastRelease) &&
                    lastRelease.OwnerSteamId == sender;
            }

            return new CraftLeaseFacts
            {
                UniqueId = canonicalId,
                ValidStation = validStation,
                LocallyOwned = tracked && locallyOwnedCrafts.Contains(canonicalId),
                HeldByOther = remoteLease && owner != sender,
                HeldBySender = remoteLease && owner == sender,
                ReleasedToOther = releasedBusy,
                // The host's own player between two items of the same recipe holds the station for its next work frame,
                // as a client's item-boundary hold does for that client.
                HostBoundaryHeld = tracked && HoldsOwnItemBoundary(target, now, out _, retireStale: false),
                IsCancel = intent == LeaseIntentCancel,
                // A pure read of the job and its settlement, asked only for a cancel.
                UnsettledForeignCancel = intent == LeaseIntentCancel &&
                    IsUnsettledForeignCancel(canonicalId, craft, sender),
                DirtyStation = released || dirtyWgoUniqueIds.Contains(canonicalId),
                UnsentHostChange = released || unsentHostChanges.Contains(canonicalId),
                ReleasedToSender = releasedToSender,
                CurrentRevision = released
                    ? ProjectSweptLeaseRevision(canonicalId)
                    : (stationLeaseRevisions.TryGetValue(canonicalId, out uint knownRevision) ? knownRevision : 0U)
            };
        }

        // The two item-boundary holds the live lane retires while it reads them, in the order it always has: a completion
        // hold that names another station, and the host's own boundary once it has ended. Only the live lane calls this.
        private void RetireStaleLeaseHolds(long canonicalId, CraftEventTarget target, float now)
        {
            if (canonicalId <= 0L) return;
            TryGetItemBoundaryHold(target, now, out _);
            HoldsOwnItemBoundary(target, now, out _);
        }

        // Whether TryGetItemBoundaryHold would retire this target's hold now: the same test it makes before it removes
        // an entry, which is a completion hold that names another station.
        private bool ItemBoundaryHoldWouldRetire(CraftEventTarget target, float now)
        {
            long uniqueId = target?.UniqueId ?? 0L;
            return uniqueId > 0L &&
                recentlyReleasedRemoteLeases.TryGetValue(uniqueId, out ReleasedRemoteLease released) &&
                released != null && released.AfterCompletion && now <= released.ExpiresAt &&
                !(released.Target != null && released.Target.NamesSameStation(target));
        }

        // Whether ExpireRemoteLease would release this station's lease now: the deadline is past (ExpireRemoteLease
        // reads an unset deadline the same way) and there is an owner to release.
        private bool LeaseSweepDue(long uniqueId, float now)
        {
            return uniqueId > 0L && remoteCraftAuthorityExpiresAt.TryGetValue(uniqueId, out float expiresAt) &&
                !(now < expiresAt) && remoteCraftAuthority.ContainsKey(uniqueId);
        }

        // The revision IncrementLeaseRevision leaves for a station that the sweep released, read without writing it. A
        // table that the guard refuses, and an untracked station of a full table, keep their value.
        private uint ProjectSweptLeaseRevision(long uniqueId)
        {
            bool known = stationLeaseRevisions.TryGetValue(uniqueId, out uint revision);
            if (!LeaseRevisionTableIsLive() || (!known && stationLeaseRevisions.Count >= CraftAuthorityIdentityState.MaxTrackedStations))
                return revision;
            if (!known) return 1U;
            return revision < uint.MaxValue ? revision + 1U : revision;
        }

        // The guard of IncrementLeaseRevision: the revision table is this receiver's live table.
        private bool LeaseRevisionTableIsLive()
        {
            var identities = craftSequenceMirror;
            return ReferenceEquals(Instance, this) && identities != null &&
                ReferenceEquals(identities, retainedCraftSequences) &&
                ReferenceEquals(stationLeaseRevisions, identities.AuthorityIds.StationLeaseRevisions);
        }

        // The reason text of a lease verdict as the lease frame carries it. A grant has none.
        private static string LeaseVerdictReason(CraftLeaseVerdict verdict)
        {
            switch (verdict)
            {
                case CraftLeaseVerdict.Granted:
                    return string.Empty;
                case CraftLeaseVerdict.InvalidStation:
                    return "invalid station or craft";
                case CraftLeaseVerdict.ForeignCancel:
                    return ForeignCancelReason;
                case CraftLeaseVerdict.StatePending:
                    return StationStatePendingReason;
                case CraftLeaseVerdict.IdentityExhausted:
                    return CraftIdentityExhaustedReason;
                default:
                    return "station is already in use";
            }
        }

        private void HandleLeaseDecision(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)
        {
            // The decision frame is retired from play (decision 58): the answer comes on the host command route.
            RefuseLegacyLeaseFrame(senderID, "decision");
        }

        // One log line per peer per session: the peers that have already been logged for a refused legacy lease frame.
        private readonly HashSet<ulong> legacyLeaseFrameLoggedFrom = new HashSet<ulong>();

        /// <summary>One bounded log line per peer per session for a legacy lease frame: the frame is refused and changes nothing.</summary>
        private void RefuseLegacyLeaseFrame(CSteamID sender, string kind)
        {
            if (!legacyLeaseFrameLoggedFrom.Add(sender.m_SteamID)) return;
            CoopMod.Logger.LogWarning($"[CraftSync] A legacy station lease {kind} frame was refused; leases are granted on the host command route.");
        }

        /// <summary>
        /// The client's application of a route answer to its pending lease request. A grant is installed and resumed as
        /// the decision frame installed it; a refusal, including code 7 ("held too long"), gets its retry delay and its
        /// refusal line. A send that never got an answer is the lost request, which says it could not reach the host.
        /// </summary>
        private void ApplyLeaseRouteOutcome(long uniqueId, uint requestId, PendingLeaseRequest pending,
            HostCommandOutcome outcome)
        {
            // The answer is applied inside the same window a decision frame was applied in: no snapshot is sent during
            // the grant's resume, so one grant sends exactly what the frame's grant sent (the start sends its own state
            // on the next frame).
            bool wasHandling = handlingCraftEvent;
            handlingCraftEvent = true;
            try
            {
                ApplyLeaseRouteOutcomeInner(uniqueId, requestId, pending, outcome);
            }
            finally
            {
                handlingCraftEvent = wasHandling;
            }
        }

        private void ApplyLeaseRouteOutcomeInner(long uniqueId, uint requestId, PendingLeaseRequest pending,
            HostCommandOutcome outcome)
        {
            if (!pendingLeaseRequests.TryGetValue(uniqueId, out PendingLeaseRequest current) ||
                !ReferenceEquals(current, pending) || pending.RequestId != requestId)
                return;

            if (outcome != null && outcome.Kind == HostCommandOutcomeKind.Completed && outcome.Result != null &&
                (outcome.Result.Disposition == HostCommandDisposition.Committed ||
                 outcome.Result.Disposition == HostCommandDisposition.Rejected) &&
                CraftLeaseCommandHandler.TryDecodeAnswer(outcome.Result.GetCanonicalResult(), out byte code,
                    out uint revision) && code != 0)
            {
                bool granted = code == CraftLeaseCommandHandler.GetResultCode(CraftLeaseVerdict.Granted);
                ApplyLeaseAnswer(uniqueId, pending, granted, revision, granted ? string.Empty : LeaseReasonForCode(code));
                return;
            }

            pendingLeaseRequests.Remove(uniqueId);
            TryShowStationRefusal(uniqueId,
                "The host could not be reached for that workstation. Nothing was spent; try again.",
                "Can't reach host");
        }

        /// <summary>The reason text of a route answer's refusal code, as the decision frame carried it.</summary>
        private static string LeaseReasonForCode(byte code)
        {
            if (code == CraftLeaseCommandHandler.NotDecidedCode) return LeaseHeldTooLongReason;
            if (code == CraftLeaseCommandHandler.InvalidStationCode) return LeaseVerdictReason(CraftLeaseVerdict.InvalidStation);
            if (code == CraftLeaseCommandHandler.GetResultCode(CraftLeaseVerdict.ForeignCancel))
                return LeaseVerdictReason(CraftLeaseVerdict.ForeignCancel);
            if (code == CraftLeaseCommandHandler.GetResultCode(CraftLeaseVerdict.StatePending))
                return LeaseVerdictReason(CraftLeaseVerdict.StatePending);
            if (code == CraftLeaseCommandHandler.GetResultCode(CraftLeaseVerdict.IdentityExhausted))
                return LeaseVerdictReason(CraftLeaseVerdict.IdentityExhausted);
            return LeaseVerdictReason(CraftLeaseVerdict.InUse);
        }

        // The refusal the held request got as the decision frame carried it, when its wait ran out.
        private const string LeaseHeldTooLongReason = "held too long";

        private void ApplyLeaseAnswer(long uniqueId, PendingLeaseRequest pending, bool granted, uint revision, string reason)
        {
            // Zero belongs to unversioned native work; MaxValue is the host's
            // exhausted tombstone. Neither is a usable versioned grant.
            if (granted && (revision == 0U || revision == uint.MaxValue)) return;

            pendingLeaseRequests.Remove(uniqueId);
            if (!granted)
            {
                pending.Failed?.Invoke();
                if (!pending.Target.IsCurrent()) return;
                stationLeaseRetryAt[uniqueId] = Time.realtimeSinceStartup +
                    (reason == StationStatePendingReason ? PendingStateRetrySeconds : RejectedLeaseRetrySeconds);
                // This player stopped while the request was on its way, and
                // the host may still hold the station for it: give that up now.
                if (TryGetCurrentItemBoundaryRelease(pending.Target.Wgo, pending.Craft, uniqueId,
                        out ItemBoundaryRelease release) && release.Stopped &&
                    ReferenceEquals(release.Target.Context.Session, pending.Target.Context.Session))
                {
                    itemBoundaryReleases.Remove(uniqueId);
                    if (Time.realtimeSinceStartup < release.ExpiresAt && pending.Craft != null &&
                        !clientStationLeases.ContainsKey(uniqueId))
                        SendAuthorityRelease(pending.Craft, release.Target);
                    if (!pending.Target.IsCurrent()) return;
                }
                // A station whose newest state is on its way may be asked for
                // again soon; other refusals wait out the full retry delay. The
                // short delay keeps a held work key from asking every frame, and
                // its line repeats at most once every two seconds per station.
                bool statePending = reason == StationStatePendingReason;
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Station lease rejected for uid={uniqueId}: {reason}");
                if (!pending.Target.IsCurrent()) return;
                if (statePending)
                {
                    if (stationBusyMessageAt.TryGetValue(uniqueId, out float shownAt) &&
                        Time.realtimeSinceStartup - shownAt < 2f)
                        return;
                    stationBusyMessageAt[uniqueId] = Time.realtimeSinceStartup;
                }
                ShowStationRefusal(
                    reason == CraftIdentityExhaustedReason
                        ? "Craft lease limit reached. Reload the campaign before starting more workstation work."
                        : reason == ForeignCancelReason
                            ? ForeignCancelLine
                            : reason == StationStatePendingReason
                                ? "That workstation just changed. Try again."
                                : "That workstation is already in use by another player.",
                    reason == CraftIdentityExhaustedReason ? "Limit reached"
                        : reason == ForeignCancelReason ? ForeignCancelBubble
                        : reason == StationStatePendingReason ? "Just changed" : "In use");
                return;
            }

            InstallGrantedClientLease(uniqueId, revision);

            try
            {
                if (!pending.Target.IsCurrent()) return;
                pending.Resume?.Invoke();
                // Resume may finish the operation or replace the whole session.
                if (!pending.Target.IsCurrent()) return;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not resume granted craft start on uid={uniqueId}: {ex.Message}");
                if (!pending.Target.IsCurrent()) return;
                // A start that committed before it threw was claimed and published by the start
                // patch's finalizer; its station goes back the queue-gated way, with its state
                // admitted first, as for a stopped holder. A bare release is only for a grant that
                // started nothing, since an event can overtake the snapshot that carries the job.
                if (pending.Craft != null && pending.Craft.is_crafting && HoldsStation(pending.Craft))
                    HandBackStation(pending.Craft);
                else
                    ReleaseUnusedStationLease(pending.Craft);
            }
        }

        // This game takes a granted lease: the grant of a lease request and the verdict of a settlement install the
        // same lease, the same way.
        private ClientLease InstallGrantedClientLease(long uniqueId, uint revision)
        {
            stationLeaseRetryAt.Remove(uniqueId);
            itemBoundaryReleases.Remove(uniqueId);
            InvalidateLocalCraftEnd(uniqueId);
            CancelPendingCraftWorkRelease(uniqueId);
            var lease = new ClientLease
            {
                Revision = revision,
                ExpiresAt = Time.realtimeSinceStartup + StationLeaseSeconds
            };
            clientStationLeases[uniqueId] = lease;
            locallyOwnedCrafts.Add(uniqueId);
            localAuthorityReleaseAt.Remove(uniqueId);
            return lease;
        }

        private void HandleAuthorityClaim(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)
        {
            long uniqueId = reader.ReadInt64();
            string objId = BoundedBinaryReads.ReadString(reader);
            string customTag = BoundedBinaryReads.ReadString(reader);
            var position = new Vector3(
                reader.ReadSingle(),
                reader.ReadSingle(),
                reader.ReadSingle());
            string craftId = BoundedBinaryReads.ReadString(reader);
            bool isWorkContinuation = reader.ReadBoolean();
            if (!CraftEventCodec.ReadClaimTail(reader, isWorkContinuation, out uint claimRevision, out byte claimDurabilityIndex, out ushort claimAmount, out ulong claimOperationId, out byte[][] claimDocuments)) return;

            if (!context.Host || !context.Authorize())
            {
                return;
            }

            var identity = new CraftStateEntry
            {
                UniqueId = uniqueId,
                ObjId = objId,
                CustomTag = customTag,
                PosX = position.x,
                PosY = position.y,
                PosZ = position.z
            };
            if (!TryResolveCraftEventTarget(context, identity, out var wgo, out var craft, out var target)) return;
            var balance = GameBalance.me;
            if (!EventIsCurrent(context, target)) return;
            CraftDefinition claimedCraft = string.IsNullOrEmpty(craftId)
                ? null
                : balance?.GetDataOrNull<CraftDefinition>(craftId);
            if (!EventIsCurrent(context, target) || !ReferenceEquals(GameBalance.me, balance) ||
                !EventIsCurrent(context, target) ||
                (claimedCraft != null && claimedCraft.id != craftId)) return;
            CraftDefinition activeCraft = craft?.current_craft;
            string activeCraftId = activeCraft?.id;
            bool activeCrafting = craft?.is_crafting == true;
            bool currentMatches =
                craft?.current_craft != null &&
                craft.current_craft.id == craftId;
            bool craftIsAvailable = currentMatches;
            if (!craftIsAvailable && claimedCraft != null && craft?.crafts != null)
            {
                for (int i = 0; i < craft.crafts.Count; i++)
                {
                    if (craft.crafts[i]?.id == craftId)
                    {
                        craftIsAvailable = true;
                        break;
                    }
                }
            }

            long canonicalId = wgo?.unique_id ?? 0L;
            ExpireRemoteLease(canonicalId, Time.realtimeSinceStartup);
            if (!EventIsCurrent(context, target)) return;
            PayerAuthoritySnapshot payerAuthority = PayerAuthoritySnapshot.Capture(this, canonicalId);
            bool PayerAuthorityIsCurrent() => payerAuthority != null && payerAuthority.IsCurrent(this);
            bool requiresPreGrantedLease =
                ShouldArbitrateStation(craft, claimedCraft);
            if (!EventIsCurrent(context, target) || !ReferenceEquals(craft?.current_craft, activeCraft) ||
                activeCraft?.id != activeCraftId || (craft?.is_crafting == true) != activeCrafting) return;
            bool holdsGrantedLease =
                canonicalId > 0L &&
                payerAuthority != null && payerAuthority.HasRemoteOwner &&
                payerAuthority.RemoteOwner == senderID.m_SteamID;
            bool conflictingLocalOwner =
                canonicalId > 0L && payerAuthority?.LocallyOwned == true;
            bool conflictingRemoteOwner =
                canonicalId > 0L &&
                payerAuthority != null && payerAuthority.HasRemoteOwner &&
                payerAuthority.RemoteOwner != senderID.m_SteamID;
            bool conflictingActiveCraft =
                craft?.is_crafting == true && !currentMatches;

            if (craft == null ||
                claimedCraft == null ||
                !craftIsAvailable ||
                (requiresPreGrantedLease && !holdsGrantedLease) ||
                conflictingLocalOwner ||
                conflictingRemoteOwner ||
                conflictingActiveCraft)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Rejected craft work authority claim from " +
                    $"{senderID.m_SteamID}: craft='{craftId}', obj='{objId}', uid={uniqueId}, " +
                    $"known={claimedCraft != null}, available={craftIsAvailable}, " +
                    $"requires_pregrant={requiresPreGrantedLease}, pregranted={holdsGrantedLease}, " +
                    $"local_owner={conflictingLocalOwner}, remote_owner={conflictingRemoteOwner}, " +
                    $"active_conflict={conflictingActiveCraft}");
                return;
            }

            // Phase B STORY-03 (B3): a start binds the operation id its payer minted. The id is judged before any authority
            // changes. An id this payer already used for another start of the session refuses the whole claim (fail closed).
            bool bindsOperation = !isWorkContinuation && claimOperationId != 0UL;
            CraftStartOperationVerdict operationVerdict = bindsOperation
                ? startOperations.Examine(senderID.m_SteamID, claimOperationId, canonicalId, craftId)
                : CraftStartOperationVerdict.Repeat;
            if (operationVerdict != CraftStartOperationVerdict.Fresh && operationVerdict != CraftStartOperationVerdict.Repeat)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Refused craft start from {senderID.m_SteamID}: operation id {claimOperationId} " +
                    $"is {operationVerdict} (craft='{craftId}', obj='{objId}', uid={canonicalId})");
                return;
            }

            // Capture the event's exact admitted station, recipe availability and craft state before the payer reader
            // can enter native Item decode/serialize callbacks. A callback that replaces the receive lifetime, target or
            // active craft must stop this start before it changes lease or custody state.
            int activeCraftAmount = craft.craft_amount;
            List<CraftDefinition> availableCraftList = craft.crafts;
            CraftDefinition[] availableCraftRows = availableCraftList == null
                ? null : availableCraftList.ToArray();
            bool PayerEventIsCurrent()
            {
                if (!EventIsCurrent(context, target) || !context.Host ||
                    context.Sender != senderID || context.Session == null ||
                    context.Session.Role != ActorOperationSessionRole.Host ||
                    !ReferenceEquals(wgo, target.Wgo) ||
                    !ReferenceEquals(craft, target.Craft) ||
                    canonicalId <= 0L ||
                    target.UniqueId != canonicalId || wgo.unique_id != canonicalId ||
                    !ReferenceEquals(craft.wgo, wgo) ||
                    !ReferenceEquals(craft.current_craft, activeCraft) ||
                    activeCraft?.id != activeCraftId ||
                    (craft.is_crafting == true) != activeCrafting ||
                    craft.craft_amount != activeCraftAmount ||
                    !ReferenceEquals(craft.crafts, availableCraftList) ||
                    !SameCraftDefinitionRows(availableCraftList, availableCraftRows) ||
                    !ReferenceEquals(GameBalance.me, balance) ||
                    claimedCraft == null || claimedCraft.id != craftId ||
                    !context.IsCurrent() || !target.IsCurrent()) return false;
                return PayerAuthorityIsCurrent();
            }

            // The decoder is callback-capable and carries this event/target proof all the way through native
            // materialization. Evaluate it before the lease and job-payer maps are changed.
            var payerClaim = new CraftPayerClaimShape(claimRevision,
                claimDurabilityIndex, claimAmount, claimDocuments);
            Func<bool> confirmedCopyIsCurrent = null;
            CraftPayerClaimVerdict payerVerdict = isWorkContinuation
                ? CraftPayerClaimVerdict.NoDocuments
                : EvaluatePayerClaim(senderID.m_SteamID, claimedCraft, craft,
                    payerClaim, context, PayerEventIsCurrent,
                    out confirmedCopyIsCurrent);
            if (!PayerEventIsCurrent()) return;

            // A fresh unversioned/native claim is still a new authority lifetime.
            // Advance its tombstone so an old nonzero completion cannot match it
            // after reset; its native revision-zero completion path stays separate.
            if (!holdsGrantedLease)
            {
                if (!context.Sequences.AuthorityIds.TryAllocateLease(canonicalId, out _))
                {
                    WarnCraftSnapshot(CraftIdentityExhaustedReason);
                    return;
                }
                remoteUnversionedCraftAuthority.Add(canonicalId);
            }
            bool boundNewOperation = bindsOperation &&
                startOperations.Bind(senderID.m_SteamID, claimOperationId, canonicalId, craftId);
            if (boundNewOperation)
                RememberJobOperation(canonicalId, claimOperationId, craftId);
            locallyOwnedCrafts.Remove(canonicalId);
            localAuthorityReleaseAt.Remove(canonicalId);
            recentlyReleasedRemoteLeases.Remove(canonicalId);
            ForgetCraftRefreshTarget(wgo);
            remoteCraftAuthority[canonicalId] = senderID.m_SteamID;
            remoteCraftAuthorityExpiresAt[canonicalId] =
                Time.realtimeSinceStartup + StationLeaseSeconds;
            RemoveCraftDirtyId(canonicalId);
            // The only expected ownership change is the start's own grant or
            // renewal above. Refresh the pin after those writes; later
            // callbacks must still see this exact owner and revision.
            payerAuthority = PayerAuthoritySnapshot.Capture(this, canonicalId);
            if (!PayerEventIsCurrent()) return;
            // Phase A (A13e): the start of a job names its payer. A claim on a job that already runs never does.
            if (!isWorkContinuation && requiresPreGrantedLease && !activeCrafting)
            {
                if (!PayerEventIsCurrent()) return;
                RecordClientStart(canonicalId, senderID.m_SteamID, claimedCraft, bindsOperation ? claimOperationId : 0UL);
                if (!PayerEventIsCurrent()) return;
                // The event proof starts at the authenticated accepted start, before the host receives the ordered
                // snapshot that can run an automatic or zero-time recipe. Replayed claims do not recreate a consumed start.
                if (boundNewOperation && claimedCraft.is_auto &&
                    TavernEventReportPolicy.IsReviewedAutomaticCraft(claimedCraft.id, claimedCraft.is_auto))
                {
                    if (!PayerEventIsCurrent()) return;
                    TavernSettlementLive.NoteAcceptedEventStart(senderID.m_SteamID, canonicalId, claimedCraft.id,
                        claimOperationId, TavernSettlementLive.HostCommandNowSeconds());
                    if (!PayerEventIsCurrent()) return;
                }
                // WP-6 stage 2 (iii-b): an accepted member start gets its custody record (refused cases change nothing).
                if (payerVerdict == CraftPayerClaimVerdict.Accepted)
                {
                    bool PayerCustodyCommitIsCurrent() =>
                        PayerEventIsCurrent() && confirmedCopyIsCurrent != null &&
                        confirmedCopyIsCurrent();
                    if (!PayerCustodyCommitIsCurrent()) return;
                    RecordMemberStartCustody(canonicalId, senderID.m_SteamID,
                        craft, claimedCraft, payerClaim,
                        PayerCustodyCommitIsCurrent);
                }
            }

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Granted craft work authority to {senderID.m_SteamID} " +
                $"for {wgo.obj_id} (uid={canonicalId}, craft={craftId}, " +
                $"continuation={isWorkContinuation})");
        }

        private static bool SameCraftDefinitionRows(List<CraftDefinition> current,
            CraftDefinition[] expected)
        {
            if (expected == null) return current == null;
            if (current == null || current.Count != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (!ReferenceEquals(current[i], expected[i])) return false;
            return true;
        }

        private void HandleAuthorityRelease(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)
        {
            long uniqueId = reader.ReadInt64();
            string objId = BoundedBinaryReads.ReadString(reader);
            string customTag = BoundedBinaryReads.ReadString(reader);
            var position = new Vector3(
                reader.ReadSingle(),
                reader.ReadSingle(),
                reader.ReadSingle());
            string craftId = BoundedBinaryReads.ReadString(reader);

            if (!context.Host || !context.Authorize())
            {
                return;
            }

            var identity = new CraftStateEntry
            {
                UniqueId = uniqueId,
                ObjId = objId,
                CustomTag = customTag,
                PosX = position.x,
                PosY = position.y,
                PosZ = position.z
            };
            if (!TryResolveCraftEventTarget(context, identity, out var wgo, out var craft, out var target)) return;
            if (wgo == null) return;
            if (!remoteCraftAuthority.TryGetValue(wgo.unique_id, out ulong owner) ||
                owner != senderID.m_SteamID)
            {
                // The player an item-boundary hold names gives the station up
                // before asking for it again: its player stopped working. The
                // station is free at once instead of at the hold's end.
                if (!remoteCraftAuthority.ContainsKey(wgo.unique_id) &&
                    recentlyReleasedRemoteLeases.TryGetValue(wgo.unique_id, out ReleasedRemoteLease hold) &&
                    hold != null && hold.AfterCompletion && hold.OwnerSteamId == senderID.m_SteamID &&
                    Time.realtimeSinceStartup <= hold.ExpiresAt && hold.CraftId == craftId &&
                    IsCraftingRecipe(craft, hold.CraftId) &&
                    hold.Target != null && hold.Target.NamesSameStation(target))
                {
                    recentlyReleasedRemoteLeases.Remove(wgo.unique_id);
                    CoopMod.Logger.LogInfo(
                        $"{LogPrefix} Dropped the item-boundary hold for {senderID.m_SteamID} on " +
                        $"{wgo.obj_id} (uid={wgo.unique_id}) after its release");
                }
                return;
            }

            if (!string.IsNullOrEmpty(craftId) &&
                craft?.current_craft != null &&
                craft.current_craft.id != craftId)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Ignored stale craft authority release from " +
                    $"{senderID.m_SteamID}: craft='{craftId}', current='{craft.current_craft.id}'");
                return;
            }

            RememberReleasedRemoteLease(wgo.unique_id, owner);
            remoteCraftAuthority.Remove(wgo.unique_id);
            remoteUnversionedCraftAuthority.Remove(wgo.unique_id);
            remoteCraftAuthorityExpiresAt.Remove(wgo.unique_id);
            IncrementLeaseRevision(wgo.unique_id);
            MarkCraftDirtyIdFromHolder(wgo.unique_id);
            ForceNextSend = true;
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Released remote craft work authority for {wgo.obj_id} " +
                $"(uid={wgo.unique_id}, progress={wgo.progress:F3})");
        }

        private void HandleCraftFinished(
            CSteamID senderID,
            BinaryReader reader,
            CraftSnapshotContext context)
        {
            if (!context.Host || !context.Authorize()) return;

            string craftId = BoundedBinaryReads.ReadString(reader);
            uint leaseRevision = reader.ReadUInt32();
            var identity = new CraftStateEntry
            {
                UniqueId = reader.ReadInt64(),
                ObjId = BoundedBinaryReads.ReadString(reader),
                CustomTag = BoundedBinaryReads.ReadString(reader),
                PosX = reader.ReadSingle(),
                PosY = reader.ReadSingle(),
                PosZ = reader.ReadSingle()
            };
            ulong operationId = reader.ReadUInt64();
            ushort iteration = reader.ReadUInt16();
            CraftStateEntry finalState = reader.ReadBoolean() ? ReadEntry(reader) : null; // Phase B STORY-03 (B4): the grammar checks both (CraftEventCodec.TryDecode).
            // Optional next state cannot redirect an old completion to another station.
            if (finalState != null &&
                ((identity.UniqueId > 0L && finalState.UniqueId > 0L && identity.UniqueId != finalState.UniqueId) ||
                 (!string.IsNullOrEmpty(identity.ObjId) && !string.IsNullOrEmpty(finalState.ObjId) &&
                  identity.ObjId != finalState.ObjId) ||
                 (!string.IsNullOrEmpty(identity.CustomTag) && !string.IsNullOrEmpty(finalState.CustomTag) &&
                  identity.CustomTag != finalState.CustomTag))) return;
            if (!TryResolveCraftEventTarget(context, identity, out var wgo, out _, out var target)) return;
            long uniqueId = wgo?.unique_id ?? identity.UniqueId;
            // Freeze authority and native state before any recipe lookup callback.
            if (!CraftCompletionAuthority.TryCapture(context, target, uniqueId, senderID.m_SteamID,
                    leaseRevision, craftId, out var authority))
            {
                if (EventIsCurrent(context, target))
                    WarnCraftSnapshot($"Rejected craft completion without current station authority/native proof: peer={senderID.m_SteamID}, uid={uniqueId}, revision={leaseRevision}.");
                return;
            }
            var balance = GameBalance.me;
            if (!authority.IsCurrent()) return;
            CraftDefinition craft = balance?.GetDataOrNull<CraftDefinition>(craftId);
            if (!authority.IsCurrent() || !ReferenceEquals(GameBalance.me, balance) ||
                !authority.IsCurrent() || craft == null || craft.id != craftId) return;

            // Phase B STORY-03 (B4): a leased completion settles only for the operation this host bound to this station and craft.
            // A revision-zero completion that names no operation keeps the legacy path (decision H5).
            // Operation identity: a completion that names an operation (leased, or revision zero from a start with an id) is booked once
            // per (sender, station, revision, recipe, operation, iteration). A revision-zero completion with no operation is the legacy
            // path and keeps its duplicate-over-loss rule: nothing is booked twice, but it has no key to refuse a second copy.
            bool namesNoOperation = leaseRevision == 0U && operationId == 0UL;
            if (!namesNoOperation && !startOperations.IsBound(operationId, uniqueId, craftId))
            {
                WarnCraftSnapshot($"Rejected craft completion: operation {operationId} is not bound to '{craftId}' on uid={uniqueId} (peer={senderID.m_SteamID}).");
                return;
            }
            // One iteration of one operation, from this sender under this lease, is settled once: the replay key names all of it.
            var completionKey = new CraftCompletionReplayKey(senderID.m_SteamID, uniqueId, leaseRevision, craftId, operationId, iteration);
            var replay = context.Sequences.CompletionReplay;
            if (!namesNoOperation && replay.Contains(completionKey)) return;
            if (!context.Authorize(authority.IsCurrent) || !authority.IsCurrent() || craft.id != craftId) return;

            bool bookkeepingAttempted = false;
            try
            {
                // Reserve immediately before the first native effect. A later
                // callback failure never turns an attempted completion into a replay.
                if (!namesNoOperation)
                {
                    // A full bounded sweep can take time even without callbacks.
                    // Recheck the admitted native/lease deadline at the effect boundary.
                    if (!PruneCraftCompletionReplay(context) || !authority.IsCurrent() || craft.id != craftId) return;
                    if (!replay.TryReserve(completionKey))
                    {
                        WarnCraftSnapshot("Rejected craft completion: replay protection is full; no native bookkeeping was attempted.");
                        return;
                    }
                }
                isApplyingRemoteCraftCompletion = true;
                try
                {
                    bookkeepingAttempted = true;
                    // Do not repeat physical outputs or client-owned quest presentation.
                    context.Save.OnFinishedCraft(craft);
                }
                finally { isApplyingRemoteCraftCompletion = false; }
                if (!authority.IsCurrent()) return;

                // Notes FI, FL, FM (decision 111): the host books this accepted completion for the sender's zombie creation.
                ZombieWorkerFinishHook.Observe(senderID.m_SteamID, uniqueId, craftId, Time.realtimeSinceStartup);
                bool appliedFinalState = false;
                if (wgo != null && finalState != null)
                {
                    var before = authority.BeginApply();
                    if (before == null) return;
                    // Native End may already have selected the next queue/amount
                    // iteration. Allow its explicit progress reset only while the
                    // original admitted authority remains unchanged.
                    appliedFinalState = ApplyEntry(wgo, finalState, allowProgressReset: true,
                        continueApply: () => context.Authorize(authority.IsCurrent),
                        preparedBefore: before, retainProjection: applied => authority.Applied = applied);
                    if (!appliedFinalState || !authority.FinishApply()) return;
                }
                if (!context.Authorize(authority.IsCurrent) || !authority.IsCurrent()) return;

                // The host books one item per completion. The holder's game
                // left the station at this item's End, before it sent this
                // completion, and asks for it again for the next item about
                // half a second later, under a fresh lease. While the station
                // goes on crafting this same recipe, hold it for that holder
                // in the gap, so that no other player is granted it mid-craft.
                // While it lasts it admits a revision-0 completion of the next
                // item from the holder only and stays; it lasts a few seconds at
                // most and ends at the holder's grant, release or departure.
                // The last item, or another recipe next, leaves no hold.
                CraftComponent stationCraft = target != null ? target.Craft : wgo?.components?.craft;
                if (leaseRevision > 0U && finalState != null && IsCraftingRecipe(stationCraft, craftId))
                    RememberItemBoundaryHold(uniqueId, senderID.m_SteamID, leaseRevision, craftId, target);
                authority.Retire();
                if (!PruneCraftCompletionReplay(context)) return;
                if (appliedFinalState)
                {
                    MarkCraftDirtyId(uniqueId);
                    ForceNextSend = true;
                    // A snapshot cannot leave from inside this handler; the
                    // next frame sends it, before the holder asks again.
                    publishBookedCompletion = true;
                    SendLocalSnapshot(force: true);
                }
                if (!EventIsCurrent(context, target)) return;
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Applied client craft completion to host progression: " +
                    $"{craftId}, uid={uniqueId}, revision={leaseRevision}, applied_final_state={appliedFinalState}");
            }
            finally
            {
                // Bookkeeping may have run before authority/native state changed
                // or threw. Its publication is not permission to retire a lease.
                if (bookkeepingAttempted) PublishPerformedCraftCompletion(context, target);
            }
        }

        private static CraftStateEntry ReadEntry(BinaryReader reader)
        {
            if (!CraftMessageCodec.EnsureWireFieldCoverage(SubCraftFinished))
                throw new InvalidDataException("Craft snapshot record coverage is unavailable.");
            var entry = new CraftStateEntry();
            entry.UniqueId = reader.ReadInt64();
            entry.ObjId = BoundedBinaryReads.ReadString(reader);
            entry.CustomTag = BoundedBinaryReads.ReadString(reader);
            entry.PosX = reader.ReadSingle();
            entry.PosY = reader.ReadSingle();
            entry.PosZ = reader.ReadSingle();
            entry.Available = reader.ReadBoolean();
            entry.IsCrafting = reader.ReadBoolean();
            entry.CurrentCraftId = BoundedBinaryReads.ReadString(reader);
            entry.CraftAmount = reader.ReadInt32();
            entry.Progress = reader.ReadSingle();
            entry.CurItemId = BoundedBinaryReads.ReadString(reader);
            entry.CurItemDur = reader.ReadSingle();
            entry.DurItemId = BoundedBinaryReads.ReadString(reader);
            entry.DurItemDur = reader.ReadSingle();
            entry.MultiqualityItemId = BoundedBinaryReads.ReadString(reader);
            entry.HasMultiqualityResult = reader.ReadBoolean();
            if (entry.HasMultiqualityResult)
            {
                entry.MultiqualityResultValueItems = reader.ReadSingle();
                entry.MultiqualityResultValuePerks = reader.ReadSingle();
                entry.MultiqualityResultValueDifficulty = reader.ReadSingle();
                entry.MultiqualityResultQp1 = reader.ReadSingle();
                entry.MultiqualityResultQp2 = reader.ReadSingle();
                entry.MultiqualityResultQp3 = reader.ReadSingle();
            }
            entry.LastCraftId = BoundedBinaryReads.ReadString(reader);
            entry.LastCraftId2 = BoundedBinaryReads.ReadString(reader);
            entry.CurLastCraftSlot = reader.ReadInt32();
            entry.IsGratitudeSpent = reader.ReadBoolean();
            entry.IsCurrentCraftGratitude = reader.ReadBoolean();
            entry.WorkerIsPaused = reader.ReadBoolean();
            entry.OperationId = reader.ReadUInt64();

            int queueCount = reader.ReadUInt16();
            entry.Queue = new List<CraftQueueEntry>(queueCount);
            for (int i = 0; i < queueCount; i++)
            {
                entry.Queue.Add(new CraftQueueEntry
                {
                    Id = BoundedBinaryReads.ReadString(reader),
                    N = reader.ReadInt32(),
                    Infinite = reader.ReadBoolean(),
                    IsGratitudePointsCraft = reader.ReadBoolean()
                });
            }

            return entry;
        }

        private WorldGameObject ResolveWGO(CraftStateEntry entry, Func<bool> continueResolve = null,
            CraftAcceptedStationTargets acceptedTargets = null)
        {
            if (entry == null || entry.UniqueId <= 0 ||
                (continueResolve != null && !continueResolve()) ||
                !CraftSnapshotTargets.TryCapture(out var targets) ||
                (continueResolve != null && !continueResolve()) ||
                !targets.TryResolve(entry, acceptedTargets, ReadBaselineIncarnationEvidence,
                    out var target, requireExactTag: !string.IsNullOrEmpty(entry.CustomTag), requireCraft: false) ||
                (continueResolve != null && !continueResolve()) || !targets.IsCandidateCurrent(target)) return null;
            return target;
        }

        private static bool IsDynamicMobCraft(CraftComponent craft)
        {
            // MobSpawner starts internal crafts such as bat_remove to control a mob's
            // local lifetime. They are not player work or shared progression. Sending
            // them through CraftSync caused every spawned bat to publish its timer over
            // and over, while spawn/combat/NPC sync already own the actual mob state.
            return craft?.wgo?.obj_def?.dynamic_mob == true;
        }

        private bool ShouldArbitrateStation(
            CraftComponent craft,
            CraftDefinition intendedCraft)
        {
            return IsSyncEnabled &&
                IsOnline &&
                !isApplyingRemoteCraftState &&
                IsExclusiveStationWork(craft, intendedCraft);
        }

        /// <summary>
        /// Whether this work takes the station lease, so that one player at a
        /// time works it. The work indicator keeps its progress record by the
        /// same rule.
        /// </summary>
        internal static bool IsExclusiveStationWork(
            CraftComponent craft,
            CraftDefinition intendedCraft)
        {
            if (craft?.wgo == null ||
                IsDynamicMobCraft(craft))
            {
                return false;
            }

            WorldGameObject wgo = craft.wgo;
            if (wgo.unique_id <= 0L ||
                wgo.is_removing ||
                string.Equals(wgo.obj_id, "grave_ground", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            CraftDefinition definition = intendedCraft ?? craft.current_craft;
            if (definition != null &&
                (definition.hidden ||
                 (!string.IsNullOrEmpty(definition.id) && definition.id.Contains(":r:"))))
            {
                return false;
            }

            return true;
        }

        private static bool IsCraftingRecipe(CraftComponent craft, string craftId) =>
            craft != null && craft.is_crafting && craft.current_craft != null &&
            !string.IsNullOrEmpty(craftId) && craft.current_craft.id == craftId;

        /// <summary>
        /// Whether a client's item-boundary hold keeps this station right now:
        /// it has not run out and the station still crafts the recipe whose
        /// item was booked. An idle station, one left with only a queue or an
        /// amount, and one crafting another recipe are not held. An expired
        /// hold stays recorded but refuses nobody; one that no longer names
        /// this station is retired, unless the caller asks without retiring.
        /// </summary>
        private bool TryGetItemBoundaryHold(CraftEventTarget target, float now,
            out ReleasedRemoteLease hold, bool retireStale = true)
        {
            hold = null;
            long uniqueId = target?.UniqueId ?? 0L;
            if (uniqueId <= 0L ||
                !recentlyReleasedRemoteLeases.TryGetValue(uniqueId, out ReleasedRemoteLease released) ||
                released == null || !released.AfterCompletion || !(now <= released.ExpiresAt))
                return false;
            // The hold names a station, not a native data proof: an inventory
            // install between two items replaces the station's data root and
            // must not end it (CraftEventTarget.NamesSameStation).
            bool sameCapturedTarget = released.Target != null && released.Target.NamesSameStation(target);
            if (!sameCapturedTarget)
            {
                // Retire only this short-lived completion hold when its source
                // target proof no longer names the current station. Ordinary
                // released-lease allowances have no Target and keep their
                // existing compatibility behavior.
                // A completion's admission asks without retiring: its proof
                // pins the record it captured.
                if (retireStale &&
                    recentlyReleasedRemoteLeases.TryGetValue(uniqueId, out ReleasedRemoteLease current) &&
                    ReferenceEquals(current, released))
                    recentlyReleasedRemoteLeases.Remove(uniqueId);
                return false;
            }
            if (!IsCraftingRecipe(target.Craft, released.CraftId)) return false;
            hold = released;
            return true;
        }

        private void RememberItemBoundaryHold(long uniqueId, ulong ownerSteamId, uint revision, string craftId,
            CraftEventTarget target)
        {
            if (uniqueId <= 0L || ownerSteamId == 0UL || string.IsNullOrEmpty(craftId) || target == null ||
                target.UniqueId != uniqueId || !target.IsCurrent() || !IsCraftingRecipe(target.Craft, craftId))
                return;

            // It replaces the release record the completion was admitted
            // under; CraftCompletionAuthority.Retire then leaves it alone.
            recentlyReleasedRemoteLeases[uniqueId] = new ReleasedRemoteLease
            {
                OwnerSteamId = ownerSteamId,
                Revision = revision,
                Unversioned = false,
                ExpiresAt = Time.realtimeSinceStartup + ItemBoundaryHoldSeconds,
                AfterCompletion = true,
                ReleasedAt = Time.realtimeSinceStartup,
                CraftId = craftId,
                Target = target
            };
        }

        private void ExpireRemoteLease(long uniqueId, float now)
        {
            if (uniqueId <= 0L ||
                !remoteCraftAuthorityExpiresAt.TryGetValue(uniqueId, out float expiresAt) ||
                now < expiresAt)
            {
                return;
            }

            remoteCraftAuthorityExpiresAt.Remove(uniqueId);
            if (remoteCraftAuthority.TryGetValue(uniqueId, out ulong owner))
            {
                RememberReleasedRemoteLease(uniqueId, owner, byExpiry: true);
                remoteCraftAuthority.Remove(uniqueId);
                remoteUnversionedCraftAuthority.Remove(uniqueId);
                IncrementLeaseRevision(uniqueId);
                MarkCraftDirtyId(uniqueId);
                ForceNextSend = true;
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Expired stale station lease for uid={uniqueId}");
            }
        }

        private void ExpireRemoteLeases(float now, Func<bool> continueMaintenance = null)
        {
            if (continueMaintenance != null && !continueMaintenance()) return;
            if (remoteCraftAuthorityExpiresAt.Count == 0)
                return;

            expiredRemoteLeaseIds.Clear();
            foreach (var pair in remoteCraftAuthorityExpiresAt)
            {
                if (now >= pair.Value)
                    expiredRemoteLeaseIds.Add(pair.Key);
            }

            for (int i = 0; i < expiredRemoteLeaseIds.Count; i++)
            {
                ExpireRemoteLease(expiredRemoteLeaseIds[i], now);
                // Expiry logs can invoke callbacks. Never mutate the next lease
                // after the maintenance owner/session has been replaced.
                if (continueMaintenance != null && !continueMaintenance()) break;
            }
            expiredRemoteLeaseIds.Clear();
        }

        private uint IncrementLeaseRevision(long uniqueId)
        {
            var identities = craftSequenceMirror;
            // Replaced receivers may still unwind cleanup callbacks. They must
            // never advance the now-shared retained map of the current receiver.
            if (!LeaseRevisionTableIsLive())
                return uint.MaxValue;
            return identities.AuthorityIds.AdvanceLeaseRevision(uniqueId);
        }

        private void RememberReleasedRemoteLease(long uniqueId, ulong ownerSteamId, bool byExpiry = false)
        {
            if (uniqueId <= 0L || ownerSteamId == 0UL)
                return;

            stationLeaseRevisions.TryGetValue(uniqueId, out uint revision);
            recentlyReleasedRemoteLeases[uniqueId] = new ReleasedRemoteLease
            {
                OwnerSteamId = ownerSteamId,
                Revision = revision,
                Unversioned = remoteUnversionedCraftAuthority.Contains(uniqueId),
                ExpiresAt = Time.realtimeSinceStartup + CompletedLeaseGraceSeconds,
                ReleasedAt = Time.realtimeSinceStartup,
                ByExpiry = byExpiry
            };
        }

        private void LogStationBusy(CraftComponent craft, ulong owner, CraftEventTarget target)
        {
            long uniqueId = craft.wgo.unique_id;
            float now = Time.realtimeSinceStartup;
            if (stationBusyMessageAt.TryGetValue(uniqueId, out float lastAt) &&
                now - lastAt < 2f)
            {
                return;
            }
            stationBusyMessageAt[uniqueId] = now;
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Blocked station use on {craft.wgo.obj_id} " +
                $"(uid={uniqueId}); station lease belongs to {owner}");
            if (!target.IsCurrent()) return;
            ShowStationRefusal("That workstation is already in use by another player.", "In use");
        }

        private void LogCancelRefused(CraftComponent craft, CraftEventTarget target)
        {
            long uniqueId = craft.wgo.unique_id;
            float now = Time.realtimeSinceStartup;
            if (stationBusyMessageAt.TryGetValue(uniqueId, out float lastAt) &&
                now - lastAt < 2f)
            {
                return;
            }
            stationBusyMessageAt[uniqueId] = now;
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Refused a craft cancel on {craft.wgo.obj_id} " +
                $"(uid={uniqueId}); this player does not hold the station");
            if (!target.IsCurrent()) return;
            ShowStationRefusal(
                "Only the host or the player holding this workstation can cancel its craft.", "Can't cancel");
        }

        private bool ApplyEntry(
            WorldGameObject wgo,
            CraftStateEntry entry,
            bool allowProgressReset = false,
            Func<bool> continueApply = null,
            SerializableWGO.SerializableCraft? preparedState = null,
            CraftNativeCapture preparedBefore = null,
            Action<CraftNativeCapture> retainProjection = null,
            CraftNativePreservation preservation = null)
        {
            if (!CraftSnapshot.HasExactRuntimeTypes(entry) || !CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot) || !Ownership.NativeCraftStateBoundary.EnsureCoverage() ||
                (preparedState.HasValue && !Ownership.NativeCraftStateBoundary.TryValidate(preparedState.Value)))
                return false;
            // Fail closed: both callers pass the authority check, and a missing one is refused.
            if (continueApply == null) return false;
            Func<bool> current = () => CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot) &&
                continueApply() && CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot) &&
                (preservation == null || preservation.IsCurrent());
            if (!current()) return false;
            var craft = wgo.components?.craft;
            if (!current()) return false;
            if (craft == null || IsDynamicMobCraft(craft)) return false;

            // A terminal handoff must keep its exact native projection until
            // queue acceptance or timeout, even if a completion marker would
            // otherwise let a host echo override local ownership.
            if (HasPendingTerminalCraftHandoff(wgo.unique_id)) return false;

            bool awaitingCanonicalCompletion =
                locallyCompletedOperations.TryGetValue(
                    wgo.unique_id,
                    out string completedCraftId);
            if (awaitingCanonicalCompletion &&
                entry.IsCrafting &&
                entry.CurrentCraftId == completedCraftId &&
                entry.Progress >= 0.999f)
            {
                CoopMod.Logger.LogDebug(
                    $"{LogPrefix} Ignored stale completed craft snapshot for " +
                    $"{wgo.obj_id} (uid={wgo.unique_id}, craft={entry.CurrentCraftId})");
                return false;
            }

            if (!awaitingCanonicalCompletion &&
                (continueApply != null ? CaptureCraftPolicy(wgo.unique_id).Preserve : ShouldPreserveLocalCraftState(wgo.unique_id)))
            {
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Ignored stale remote craft state for locally-owned " +
                    $"{wgo.obj_id} (uid={wgo.unique_id}): incoming crafting={entry.IsCrafting}, " +
                    $"craft='{entry.CurrentCraftId}', progress={entry.Progress:F2}");
                return false;
            }

            try
            {
                var before = preparedBefore;
                if (before == null && !CraftNativeCapture.TryCapture(wgo, craft, out before)) return false;
                if (!before.IsCurrent()) return false;
                var previous = before.CopyEntry();
                // Only prepared sparse snapshots supply this proof. Completion
                // transitions and direct applies retain the native deserializer.
                // A once-eligible proof can fail, never fall back destructively.
                if (preservation != null && (allowProgressReset ||
                    !CraftNativeProjection.CanPreserveSerializedState(previous, entry) ||
                    !preservation.MatchesItemPresence(entry))) return false;
                bool sameActiveOperation =
                    craft.is_crafting &&
                    entry.IsCrafting &&
                    craft.current_craft != null &&
                    craft.current_craft.id == entry.CurrentCraftId;
                // Validated state carries a leased station's progress, a
                // lower value included. A larger copy here came from other
                // players' reports and progress updates, which only raise it
                // and cannot tell one item from the next: a queue edit or an
                // added amount between two snapshots hides an item boundary
                // from any count of remaining items. Only a client going on
                // with the item it began after leaving the station at an End
                // keeps its own larger progress, until it holds the station
                // again. Shared work takes no lease and keeps the larger
                // progress, as several players add to it at once.
                bool keepsLargerProgress = sameActiveOperation && !allowProgressReset &&
                    KeepsLargerProgress(craft, wgo.unique_id, wgo);
                float appliedProgress = keepsLargerProgress
                    ? Mathf.Max(previous.Progress, entry.Progress)
                    : entry.Progress;
                var expected = CraftNativeProjection.Expected(previous, entry, appliedProgress);

                var serializable = preparedState ?? BuildSerializableCraft(entry);
                if (!Ownership.NativeCraftStateBoundary.TryValidate(serializable)) return false;
                if (!current()) return false;
                if (!before.IsCurrent()) return false;

                presentedCraftStates.Remove(wgo.unique_id);
                CraftNativeCapture applied = null;
                isApplyingRemoteCraftState = true;
                try
                {
                    // Phase D d-craft4r: the host holds its own running part's parameters across a native re-install.
                    if (!HoldBodyPartParameters(craft, entry, out var bodyPartHold)) return false;
                    if (preservation == null) craft.DeserializeCraftComponent(serializable);
                    if (!current() || (preservation != null && !before.IsCurrent())) return false;
                    // Both durability targets were normalized and alias-checked
                    // during preparation. These passive writes retain the exact
                    // native Items and their consumed-material aliases.
                    if (preservation != null && !preservation.TryApplyDurability()) return false;
                    // Only the pending list changes. Native queue APIs may start
                    // a job and spend inputs; this detached swap does neither.
                    if (preservation != null && !preservation.TryApplyQueue()) return false;
                    // A member's body part takes the host's parameters (a second job replaces the previous part's set).
                    if (!RestoreBodyPartParameters(craft, entry, bodyPartHold)) return false;
                    wgo.progress = Mathf.Clamp01(appliedProgress);
                    wgo.is_current_craft_gratitude =
                        entry.IsCurrentCraftGratitude;
                    // Native deserialization omits this already-transmitted field.
                    // Install its backing value without another callback, then use
                    // the same guarded native bubble refresh as the other fields.
                    if (!CraftNativeWorkerPause.TryWrite(craft, entry.WorkerIsPaused)) return false;
                    if (preservation != null)
                    {
                        // Freeze the expected write result before presentation can
                        // call out. Later callbacks cannot hide an earlier mismatch.
                        if (!preservation.IsCurrent() || !CraftNativeCapture.TryCapture(wgo, craft, out applied) ||
                            !CraftNativeProjection.Matches(expected, applied.CopyEntry()) || !applied.IsCurrent()) return false;
                        retainProjection?.Invoke(applied);
                        if (!current() || !applied.IsCurrent()) return false;
                        wgo.OnCraftStateChanged();
                        if (!current() || !applied.IsCurrent()) return false;
                    }
                    try { craft.RefreshComponentBubbleData(false); }
                    catch { if (continueApply != null || preservation != null) return false; }
                    if (!current()) return false;
                    if (preservation != null)
                    {
                        if (!applied.IsCurrent()) return false;
                    }
                    else if (!CraftNativeCapture.TryCapture(wgo, craft, out applied) ||
                        !CraftNativeProjection.Matches(expected, applied.CopyEntry()) || !applied.IsCurrent())
                    {
                        CoopMod.Logger.LogWarning($"{LogPrefix} Native craft projection mismatch after apply (uid={wgo.unique_id}); stopping this message.");
                        return false;
                    }
                    if (preservation == null) retainProjection?.Invoke(applied);
                }
                finally
                {
                    isApplyingRemoteCraftState = false;
                }

                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Applied craft state to {wgo.obj_id} " +
                    $"(uid={wgo.unique_id}): crafting={entry.IsCrafting}, " +
                    $"craft={entry.CurrentCraftId}, progress={appliedProgress:F2}, " +
                    $"queue={entry.Queue?.Count ?? 0}");
                if (!current()) return false;
                if (!applied.IsCurrent()) return false;
                // An authoritative idle, different-recipe or replacement
                // state ends the item-boundary allowance. This check also
                // drops an expired or stale target binding without consulting
                // live session callbacks during admission.
                RetireItemBoundaryReleaseIfOperationChanged(wgo, craft);
                // The callers apply a host snapshot on a client, and on the
                // host the holder's own snapshot or a completion its lease or
                // the legacy rule admitted. Where that state set this game's
                // progress, the work indicator's record for the station follows
                // it, so other players' reports, which only raise that record,
                // go on from this progress and not from a finished item's.
                // Where this game kept its larger progress (shared work, or a
                // client's own work after an End) the record is left alone.
                if (!keepsLargerProgress)
                    WorkIndicatorSync.Instance?.ResetCraftProgressRecord(
                        wgo, entry.IsCrafting ? entry.CurrentCraftId : null, appliedProgress);
                if (awaitingCanonicalCompletion &&
                    (!entry.IsCrafting ||
                     entry.CurrentCraftId != completedCraftId ||
                     entry.Progress < 0.999f))
                {
                    locallyCompletedOperations.Remove(wgo.unique_id);
                }
                return true;
            }
            catch (Exception ex)
            {
                isApplyingRemoteCraftState = false;
                CoopMod.Logger.LogWarning($"{LogPrefix} Error applying craft state to {wgo.obj_id}: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Client: whether a work start makes this station's work this game's
        /// own. At a station that takes a lease only the host's grant does
        /// that, together with the lease: the host refuses a bare claim there
        /// and never records this player as the holder, so a work start the
        /// game did not own already leaves the station alone and the start
        /// gate asks for it on the next frame. Shared work takes no lease.
        /// </summary>
        private bool MayTakeLocalStationWork(CraftComponent craft, CraftEventTarget target, long uniqueId)
        {
            if (locallyOwnedCrafts.Contains(uniqueId)) return true;
            bool arbitrate = ShouldArbitrateStation(craft, craft.current_craft);
            return target.IsCurrent() && !arbitrate;
        }

        /// <summary>
        /// Client: the start gate lets work go on without asking while this game
        /// still owns the station's work, or, for the tool's continuing work
        /// only, across its own item boundary: its item End left the station,
        /// the same recipe goes on and its player has not stopped since, and
        /// the host holds the station for it in that gap. The half-second
        /// release grace alone only keeps this game's state from older
        /// snapshots; after a stop or hand-back the host may already have given
        /// the station to another player, so a new start asks for it.
        /// </summary>
        private bool ContinuesLocalStationWork(CraftEventTarget target, CraftComponent craft, long uniqueId,
            bool continuingWork)
        {
            if (locallyOwnedCrafts.Contains(uniqueId)) return true;
            return continuingWork && ShouldPreserveLocalCraftState(uniqueId) &&
                TryGetCurrentItemBoundaryRelease(target.Wgo, craft, uniqueId, out ItemBoundaryRelease release) &&
                !release.Stopped && ReferenceEquals(release.Target.Context.Session, target.Context.Session);
        }

        private bool ShouldPreserveLocalCraftState(long uniqueId)
        {
            if (locallyOwnedCrafts.Contains(uniqueId))
                return true;

            if (!localAuthorityReleaseAt.TryGetValue(
                    uniqueId,
                    out float releaseAt))
            {
                return false;
            }

            if (Time.realtimeSinceStartup < releaseAt)
                return true;

            localAuthorityReleaseAt.Remove(uniqueId);
            return false;
        }

        private static List<CraftComponent.CraftQueueItem> BuildQueueList(List<CraftQueueEntry> entries)
        {
            if (entries == null || entries.Count == 0)
                return new List<CraftComponent.CraftQueueItem>();

            var result = new List<CraftComponent.CraftQueueItem>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                result.Add(new CraftComponent.CraftQueueItem
                {
                    id = entries[i].Id,
                    n = entries[i].N,
                    infinite = entries[i].Infinite,
                    is_gratitude_points_craft = entries[i].IsGratitudePointsCraft
                });
            }
            return result;
        }

        private static CraftDefinition.MultiqualityCraftResult BuildMultiqualityResult(CraftStateEntry entry)
        {
            if (!entry.HasMultiqualityResult) return null;
            var result = new CraftDefinition.MultiqualityCraftResult();
            result.value_items = entry.MultiqualityResultValueItems;
            result.value_perks = entry.MultiqualityResultValuePerks;
            result.value_difficulty = entry.MultiqualityResultValueDifficulty;
            result.qp_1 = entry.MultiqualityResultQp1;
            result.qp_2 = entry.MultiqualityResultQp2;
            result.qp_3 = entry.MultiqualityResultQp3;
            return result;
        }

    }
}
