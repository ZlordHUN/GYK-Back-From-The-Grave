using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        private sealed class NativeStateReadiness
        {
            public MainGame Game;
            public GameSave Save;
            public WorldGameObject Player;
            public object PlayerData, Map, Root, Quests, Logics;
            public CharacterHandleContinuation LocalCharacter;
            public int CompletedFrame;
            public StateReceiverReady Request;
            public bool Announced;
            public bool SendingReady, ApplyingInitialBaseline;
            public readonly AppliedInitialBaseline Inventory = new AppliedInitialBaseline();
            public readonly AppliedInitialBaseline Technology = new AppliedInitialBaseline();
            public readonly AppliedInitialBaseline Workers = new AppliedInitialBaseline();
            public readonly AppliedInitialBaseline Weather = new AppliedInitialBaseline();
            public readonly AppliedInitialBaseline QuestRecords = new AppliedInitialBaseline();
            public readonly AppliedInitialBaseline Navigation = new AppliedInitialBaseline();
            public readonly AppliedInitialBaseline Dungeons = new AppliedInitialBaseline();
            public readonly AppliedInitialBaseline Parity = new AppliedInitialBaseline();
            public readonly AppliedInitialBaseline Craft = new AppliedInitialBaseline();
            public float NextSendAt;
            // Client side: the joining player's hold for its starting data. Begun
            // once, released once, never re-armed; see TickJoinerBaselineHold.
            public bool HoldBegun, HoldReleased, HoldFailed;
            public float HoldHeldSeconds, HoldLastObservedAt;
            public int HoldAppliedShown = -1;
            // Client side: the final convergence notice. AgreedDigest is the SHA-256 of
            // the summary the host announced and this player derived from its own
            // retained offers too; the hold releases only while that is still what its
            // own record says. NoticeSequence is a request-scoped high-water mark, so
            // duplicate and delayed notices from earlier digest episodes are ignored.
            public byte[] AgreedDigest;
            public ulong NoticeSequence;
            // Client side: an authenticated invocation-roster checkpoint offer makes
            // the receipt required before readiness may exist. Completion is set only
            // after the exact local character installation publishes its receipt.
            public bool PartyLoadRequired { get; set; }
            public bool PartyLoadComplete { get; set; }
            public ulong PartyAppliedHeadRevision { get; set; }
            public byte[] PartyAppliedHeadDigest { get; set; }
            // Client side: the latest later-head verdict from a real transfer offer,
            // and the bounded observer that produced it. Kept as object so reduced
            // coordinator harnesses need no portable-helper type.
            public object PartyHeadObserver { get; set; }
            public object PartyObservedOffer { get; set; }
            public byte PartyLaterHeadVerdict { get; set; }
            // Client side: a notice whose previous-revision link is not the head this
            // receiver holds. The gap is recorded here; recovery still takes the
            // checkpoint path. The count is per notice, the pair is the last gap seen.
            public int PartyNoticeGapObservations { get; set; }
            public ulong PartyNoticeGapHeadRevision { get; set; }
            public ulong PartyNoticeGapLinkRevision { get; set; }
            // Client side: the full-party convergence lane, the last receipt
            // confirmation still being delivered, and a bounded recovery request.
            public object PartyLane { get; set; }
            public byte[] PartyConfirmationDigest { get; set; }
            public ulong PartyConfirmationHead { get; set; }
            public int PartyConfirmationAttempts { get; set; }
            public int PartyConfirmationEpisodes { get; set; }
            public float PartyConfirmationNextAt { get; set; }
            public bool PartyRecoveryRequired { get; set; }
            public ulong PartyRecoveryRevision { get; set; }
            public byte[] PartyRecoveryDigest { get; set; }
            public int PartyRecoveryAttempts { get; set; }
            public float PartyRecoveryNextAt { get; set; }
            // The exact published head that the bounded recovery request must
            // cover. An older transaction receipt cannot close this episode.
            public ulong PartyRecoveryTargetRevision { get; set; }
            public byte[] PartyRecoveryTargetDigest { get; set; }
            // The head the last successful replay reached: the only head whose
            // host receipt this player takes without an open recovery answer.
            public PartyReplayedHead PartyReplayArm { get; set; }
            // The head of a replay that failed while recovering toward it. Until
            // this player asks for the checkpoint fallback, a receipt for that head
            // from the same envelope is not taken.
            public ulong PartyReplayFailedRevision { get; set; }
            // Host side: one proactive head notice episode for the active party.
            public ulong PartyPublishedHeadRevision { get; set; }
            public byte[] PartyPublishedHeadDigest { get; set; }
            public int PartyPublishedNoticeAttempts { get; set; }
            public float PartyPublishedNoticeNextAt { get; set; }
            // Client side: the newest unsent receipt for each optional refresh lane.
            public readonly PendingRefreshReceipt WorldObjectReceipt = new PendingRefreshReceipt();
            public readonly PendingRefreshReceipt DlcRefugeeReceipt = new PendingRefreshReceipt();
            public readonly PendingRefreshReceipt DlcTavernReceipt = new PendingRefreshReceipt();
            // Client side: how each DLC refresh lane settled for this request, as the
            // summary writes it. Applied keeps the sequence and digest of the exact payload
            // the receiver applied; not applicable keeps neither. A stale answer changes nothing.
            public readonly RefreshSettlement DlcRefugeeSettlement = new RefreshSettlement();
            public readonly RefreshSettlement DlcTavernSettlement = new RefreshSettlement();
        }

        private sealed class RefreshSettlement
        {
            public byte Status = BaselineConvergencePolicy.SummaryNotRequired;
            public ulong Sequence;
            public byte[] Digest;
        }

        // An optional refresh lane's result waiting to be reported to the host. The host
        // does not repeat a refresh, so a receipt the transport refused is tried again.
        private sealed class PendingRefreshReceipt
        {
            public StateBaselineMessage Message;
            public int Attempts;
            public float NextAt;
        }

        private sealed class NativeHostReadinessProof
        {
            public ActorOperationSessionBinding Session;
            public SteamP2PManager Transport;
            public NativeStateReadiness State;
            public object Time;
            public object Environment;
            public object WorldObjects;
            public object WorldPoints;
            public GameLoadSync LoadSync;
        }

        // The solo twin of NativeHostReadinessProof. It is a separate class so a proof of one
        // mode is never accepted by the other mode's check.
        private sealed class NativeSoloHostReadinessProof
        {
            public ActorOperationSessionBinding Session;
            public SteamP2PManager Transport;
            public NativeStateReadiness State;
            public object Time;
            public object Environment;
            public object WorldObjects;
            public object WorldPoints;
            public GameLoadSync LoadSync;
        }

        private sealed class PendingStateReceiver
        {
            public StateReceiverReady Request;
            public CharacterHandleContinuation Character;
            public bool Dispatched;
            public int NextBaseline;
            public float NextRefreshAt;
            public readonly PendingInitialBaseline Technology = new PendingInitialBaseline();
            public readonly PendingInitialBaseline Inventory = new PendingInitialBaseline();
            public readonly PendingInitialBaseline Workers = new PendingInitialBaseline();
            public readonly PendingInitialBaseline Weather = new PendingInitialBaseline();
            public readonly PendingInitialBaseline QuestRecords = new PendingInitialBaseline();
            public readonly PendingInitialBaseline Navigation = new PendingInitialBaseline();
            public readonly PendingInitialBaseline Dungeons = new PendingInitialBaseline();
            public readonly PendingInitialBaseline Parity = new PendingInitialBaseline();
            public readonly PendingInitialBaseline Craft = new PendingInitialBaseline();
            // Host side, per admission: JoinConverged once every required lane was
            // seen applied (a lane failing later is only reported); LoadFailed
            // once a required lane failed before that, which fails this peer's
            // load: no further offers on any lane, and a bounded number of
            // attempts to ask it to leave. See MarkPeerLoadFailed.
            public bool JoinConverged;
            public float EnrolledAt;
            public bool LoadFailed;
            public StateBaselineKind LoadFailedLane;
            public BaselineFailureReason LoadFailedReason;
            public bool LoadFailureNoticeSent;
            public int LoadFailureNoticeAttempts;
            public float NextLoadFailureNoticeAt;
            // Host side: the final convergence notice. NoticeDigest is the SHA-256 of the
            // summary the current notice episode announces (null when nothing is
            // announced); NoticeAttempts bounds retries within that episode, while
            // NoticeSequence stays monotonic across episodes. The episode's first sequence
            // and at most five judged reports are retained to reject stale answers. An
            // episode ends when the request stops being converged or its summary changes.
            public byte[] NoticeDigest;
            public int NoticeAttempts;
            public ulong NoticeSequence;
            public ulong NoticeEpisodeFirstSequence;
            public readonly HashSet<ulong> ReportedNoticeSequences = new HashSet<ulong>();
            public float NextNoticeAt;
            public bool JoinReleased;
            public bool JoinEverReleased;
            public bool MalformedReportLogged;
            // Host side: the exact party checkpoint expectation recorded from the
            // authenticated transfer source for this actor. Present means an accepted
            // source named this actor's head/roster; SelectionAccepted means the real
            // transfer selection agreement was accepted. Neither is proof that the
            // actor installed its own record.
            public bool PartyExpectationPresent { get; set; }
            public bool PartySelectionAccepted { get; set; }
            public ulong PartyExpectedHeadRevision { get; set; }
            public byte[] PartyExpectedHeadDigest { get; set; }
            public byte[] PartyExpectedReceiptDigest { get; set; }
            public PartyCheckpointConvergenceBinding PartyExpectationBinding { get; set; }
            // Host side: the optional refresh lanes this admission is offered. They are
            // tracked and reported, never required: see PendingRefreshLane.
            public readonly PendingRefreshLane WorldObjects = new PendingRefreshLane();
            public readonly PendingRefreshLane DlcRefugees = new PendingRefreshLane();
            public readonly PendingRefreshLane DlcTavern = new PendingRefreshLane();
        }

        // One optional refresh lane of one admission. The refresh itself is a broadcast the
        // sync component makes; what is tracked is the identity of the snapshot that went
        // out (its sequence and the SHA-256 of its exact bytes) and the receiver's receipt
        // for exactly that. Settled means the receiver applied it or said it does not apply.
        private sealed class PendingRefreshLane
        {
            public object Receiver;
            public ulong OfferGeneration;
            public uint OfferSequence;
            public byte[] OfferDigest;
            public bool Failed, Settled, NeedsRefresh;
            public BaselineFailureReason FailureReason;
            public float NextJudgeAt;
        }

        private sealed class PendingInitialBaseline
        {
            public StateBaselineMessage Offer;
            public object Receiver;
            public object ReceiverLifetime;
            public object TransportPeerLifetime;
            public bool Applied;
            // Survives receiver/token replacement so a reset weather/quest/navigation component
            // cannot recreate an old wire offer and borrow its delayed ACK.
            public ulong LastOfferedSequence;
            // Parity's shared sequence allocator restarts with a local RNET
            // nonce. Keep its anti-replay high-water mark scoped to that exact
            // outgoing transport incarnation, independently for each peer.
            public ulong LastOfferedTransportNonce;
            public bool HasOfferedSequence; // Quest/navigation first sequence zero is valid.
            public float NextSendAt;
            // Counts the offers adopted on this lane in this request. It is the
            // revision the convergence tracker is given, because the wire
            // sequence is not strictly increasing inside one request: parity's
            // allocator restarts with the local transport, and a replaced
            // technology or worker component starts its cursor again.
            public ulong OfferGeneration;
            // Terminal for this request: the lane spent its reconcile, stale or
            // lost-offer bound. Only a new admission (a new pending entry) clears it.
            public bool Failed;
            public BaselineFailureReason FailureReason;
        }

        private sealed class AppliedInitialBaseline
        {
            public StateBaselineMessage Offer;
            public object Receiver;
            public object ReceiverLifetime;
            public object TransportPeerLifetime;
        }

        private ActorOperationSessionBinding stateReceiverSession;
        private SteamP2PManager stateReceiverTransport;
        private NativeStateReadiness nativeStateReadiness;
        private readonly Dictionary<ulong, PendingStateReceiver> pendingStateReceivers =
            new Dictionary<ulong, PendingStateReceiver>();
        private bool tickingStateReceiverReadiness;
        private const float StateReceiverRetrySeconds = 1f;
        private const float StateReceiverMaintenanceSeconds = 0.25f;
        private float nextStateReceiverMaintenanceAt;

        // Host-side progress of every enrolled receiver request. It is fed only
        // by offers this coordinator adopted and by the exact receipts it has
        // already validated; a send result or a transport ACK never reaches it.
        private readonly BaselineConvergenceTracker baselineConvergence =
            new BaselineConvergenceTracker();

        // The lanes a receiver request must apply before it has converged.
        // Every snapshot kind the coordinator ticks is listed, so a lane cannot
        // be offered without also being required. Only the nine targeted lanes
        // belong here. The world-object and DLC refreshes are tracked beside them as
        // optional lanes (below): neither the convergence record, the join, the
        // summary nor the joining player's hold counts them.
        private static readonly byte[] RequiredBaselineLanes =
        {
            (byte)StateBaselineKind.InventorySnapshot,
            (byte)StateBaselineKind.ParitySnapshot,
            (byte)StateBaselineKind.CraftSnapshot,
            (byte)StateBaselineKind.TechnologySnapshot,
            (byte)StateBaselineKind.WorkerSnapshot,
            (byte)StateBaselineKind.WeatherSharedSnapshot,
            (byte)StateBaselineKind.QuestSharedSnapshot,
            (byte)StateBaselineKind.ZoneNavSharedSnapshot,
            (byte)StateBaselineKind.DungeonSavedSnapshot
        };

        // The optional refresh lanes every request carries: the world-object snapshot, applied in
        // budgeted frames, with a minute's stall window; and the two DLC refresh lanes, with the
        // standard window. None of them is required until the host offers its snapshot in this
        // request (see TryRequireOfferedLane): a host that cannot offer a lane never holds a join on
        // it. A failed optional lane fails nobody's load and is not part of the aggregate or the hold.
        private static readonly byte[] OptionalRefreshLanes =
        {
            (byte)StateBaselineKind.WorldObjectSnapshot,
            (byte)StateBaselineKind.DlcRefugeeSnapshot,
            (byte)StateBaselineKind.DlcTavernSnapshot
        };

        private static readonly float[] OptionalRefreshWindows =
        {
            BaselineConvergencePolicy.RefreshStallAfterSeconds,
            BaselineConvergencePolicy.StallAfterSeconds,
            BaselineConvergencePolicy.StallAfterSeconds
        };

        /// <summary>
        /// Raised once when a lane of a reachable peer stops making progress for
        /// good: actor, lane, reason. It is a report for observers. The host's own
        /// reaction does not subscribe to it: it runs at the failure site, before
        /// any observer, so a throwing or missing observer cannot skip it (see
        /// MarkPeerLoadFailed).
        /// </summary>
        internal event Action<ulong, StateBaselineKind, BaselineFailureReason> PeerBaselineFailed;

        private void ResetStateReceiverReadiness()
        {
            var held = nativeStateReadiness;
            ResetPartyCheckpointConvergence();
            nativeStateReadiness = null;
            stateReceiverSession = null;
            stateReceiverTransport = null;
            pendingStateReceivers.Clear();
            baselineConvergence.Clear();
            nextStateReceiverMaintenanceAt = 0f;
            // A joining player's hold never outlives the readiness it waits on.
            EndJoinerBaselineHold(held);
        }

        /// <summary>
        /// The host's view of one enrolled peer's initial baselines. Converged
        /// means every receipted lane was confirmed by an exact applied receipt
        /// under the peer's current request; it says nothing about world-object
        /// or DLC refreshes, which have no receipt, and it is not a gameplay
        /// release. A peer with no enrolled request is Unknown, never Converged.
        /// </summary>
        internal BaselineConvergence GetPeerBaselineConvergence(ulong peer)
        {
            return pendingStateReceivers.TryGetValue(peer, out var pending) && pending?.Request != null
                ? baselineConvergence.GetConvergence(peer, pending.Request.RequestId)
                : BaselineConvergence.Unknown;
        }

        /// <summary>One lane's recorded progress for an enrolled peer, for diagnostics.</summary>
        internal bool TryGetPeerBaselineLane(
            ulong peer, StateBaselineKind kind, out BaselineLaneProgress progress)
        {
            if (pendingStateReceivers.TryGetValue(peer, out var pending) && pending?.Request != null)
                return baselineConvergence.TryGetLane(peer, pending.Request.RequestId, (byte)kind, out progress);
            progress = new BaselineLaneProgress();
            return false;
        }

        // Reports a terminal lane. The observer runs last and its failure is
        // contained, so it can neither skip the warning nor break the tick.
        private void ReportPeerBaselineFailed(
            ulong peer, StateBaselineKind kind, BaselineFailureReason reason)
        {
            CoopMod.Logger.LogWarning("[StateReadiness] " + kind + " baseline failed for " + peer +
                " (" + reason + "); no further offer is sent on this lane for this request.");
            var observers = PeerBaselineFailed;
            if (observers == null) return;
            try
            {
                observers(peer, kind, reason);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[StateReadiness] Baseline failure observer threw: " + ex.Message);
            }
        }

        private static bool SameStateReceiverSession(
            ActorOperationSessionBinding a, ActorOperationSessionBinding b) =>
            a != null && b != null && a.LobbyId == b.LobbyId && a.HostSteamId == b.HostSteamId &&
            a.Epoch == b.Epoch && a.LocalActorSteamId == b.LocalActorSteamId && a.Role == b.Role;

        private void EnsureStateReceiverSession(
            SteamP2PManager transport, ActorOperationSessionBinding binding)
        {
            if (ReferenceEquals(stateReceiverTransport, transport) &&
                SameStateReceiverSession(stateReceiverSession, binding)) return;
            ResetStateReceiverReadiness();
            stateReceiverTransport = transport;
            stateReceiverSession = binding;
        }

        private bool IsStateReceiverSessionCurrent(ActorOperationSessionBinding expected)
        {
            var transport = stateReceiverTransport;
            return expected != null && ReferenceEquals(stateReceiverSession, expected) &&
                transport != null && ReferenceEquals(transport, SteamP2PManager.Instance) &&
                transport.TryGetStateReceiverSession(out var current) &&
                SameStateReceiverSession(expected, current) &&
                ReferenceEquals(stateReceiverSession, expected) &&
                ReferenceEquals(stateReceiverTransport, transport) &&
                ReferenceEquals(transport, SteamP2PManager.Instance);
        }

        /// <summary>
        /// Native completion is stronger than game_started: vanilla briefly sets
        /// that flag during map restoration. The caller is the native completion
        /// postfix; no network request is sent on that native initialization stack.
        /// </summary>
        public void NotifyNativeStateInitialized(MainGame game)
        {
            if (game == null || !ReferenceEquals(game, MainGame.me) ||
                game.save == null || game.player == null || game.player.data == null ||
                game.save.map == null || game.world_root == null) return;
            var candidate = new NativeStateReadiness
            {
                Game = game, Save = game.save, Player = game.player,
                PlayerData = game.player.data, Map = game.save.map, Root = game.world_root,
                Quests = game.save.quests, Logics = game.save.game_logics,
                CompletedFrame = Time.frameCount
            };
            var transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetStateReceiverSession(out var session)) return;
            EnsureStateReceiverSession(transport, session);
            var expected = stateReceiverSession;
            if (nativeStateReadiness != null) return; // duplicate hook never rearms a request
            if (!SteamIdCharacterResolver.TryResolveLocal(out var handle, out _) ||
                handle.SteamId != session.LocalActorSteamId ||
                !SteamIdCharacterResolver.TryCapture(handle, out candidate.LocalCharacter, out _) ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(handle, out var player, out _) ||
                !ReferenceEquals(player, candidate.Player) ||
                !IsStateReceiverSessionCurrent(expected) || !HasSameNativeState(candidate) ||
                nativeStateReadiness != null) return;
            nativeStateReadiness = candidate;
            nextStateReceiverMaintenanceAt = 0f;
        }

        private static bool HasSameNativeState(NativeStateReadiness state) =>
            state != null && state.Game != null && state.Save != null && state.Player != null &&
            state.PlayerData != null && state.Map != null && state.Root != null &&
            state.Quests != null && state.Logics != null &&
            state.Game.world_root != null &&
            ReferenceEquals(MainGame.me, state.Game) && ReferenceEquals(state.Game.save, state.Save) &&
            ReferenceEquals(state.Game.player, state.Player) && ReferenceEquals(state.Player.data, state.PlayerData) &&
            ReferenceEquals(state.Save.map, state.Map) && ReferenceEquals(state.Game.world_root, state.Root) &&
            ReferenceEquals(state.Save.quests, state.Quests) && ReferenceEquals(state.Save.game_logics, state.Logics);

        private bool IsNativeReceiverReady(
            ActorOperationSessionBinding session, NativeStateReadiness state)
        {
            var time = TimeOfDay.me;
            var environment = EnvironmentEngine.me;
            var objects = WorldMap.objs;
            var points = WorldMap.gd_points;
            if (!ReferenceEquals(nativeStateReadiness, state) || !HasSameNativeState(state) ||
                !MainGame.game_started || Time.frameCount <= state.CompletedFrame ||
                !IsOnlineCoopEnabled || IsHost != (session.Role == ActorOperationSessionRole.Host) ||
                GameLoadSync.Instance?.IsWaitingForSync == true ||
                objects == null || points == null ||
                time == null || environment == null) return false;
            if (!SteamIdCharacterResolver.TryResume(state.LocalCharacter, out var local, out _) ||
                local.SteamId != session.LocalActorSteamId ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(local, out var player, out _) ||
                !ReferenceEquals(player, state.Player) || !IsStateReceiverSessionCurrent(session)) return false;
            return ReferenceEquals(nativeStateReadiness, state) && HasSameNativeState(state) &&
                MainGame.game_started && IsOnlineCoopEnabled &&
                IsHost == (session.Role == ActorOperationSessionRole.Host) &&
                GameLoadSync.Instance?.IsWaitingForSync != true &&
                ReferenceEquals(time, TimeOfDay.me) && ReferenceEquals(environment, EnvironmentEngine.me) &&
                ReferenceEquals(objects, WorldMap.objs) && ReferenceEquals(points, WorldMap.gd_points) &&
                SteamIdCharacterResolver.TryResume(state.LocalCharacter, out var resumed, out _) &&
                ReferenceEquals(local, resumed);
        }

        /// <summary>
        /// Confirms the host is past native world restoration for the exact
        /// actor-operation session. This reuses the captured native completion
        /// proof; game_started alone is intentionally insufficient while a save
        /// or map replacement is in progress.
        /// </summary>
        internal bool IsCurrentNativeHostStateReady(
            ActorOperationSessionBinding expected)
        {
            if (expected == null ||
                expected.Role != ActorOperationSessionRole.Host ||
                expected.LocalActorSteamId == 0UL ||
                expected.LocalActorSteamId != expected.HostSteamId ||
                !IsOnlineCoopEnabled || !IsHost ||
                !ReferenceEquals(stateReceiverSession, expected) ||
                !ReferenceEquals(stateReceiverTransport, SteamP2PManager.Instance))
            {
                return false;
            }

            NativeStateReadiness state = nativeStateReadiness;
            if (state == null || !IsNativeReceiverReady(expected, state))
                return false;

            // IsNativeReceiverReady performs callback-capable character
            // resolution. Recheck the proof by exact references afterward.
            return ReferenceEquals(nativeStateReadiness, state) &&
                ReferenceEquals(stateReceiverSession, expected) &&
                ReferenceEquals(stateReceiverTransport, SteamP2PManager.Instance) &&
                IsStateReceiverSessionCurrent(expected) &&
                HasSameNativeState(state) && MainGame.game_started &&
                IsOnlineCoopEnabled && IsHost &&
                GameLoadSync.Instance?.IsWaitingForSync != true;
        }

        internal bool TryCaptureCurrentNativeHostReadinessProof(
            ActorOperationSessionBinding expected,
            out object proof)
        {
            proof = null;
            if (!IsCurrentNativeHostStateReady(expected))
                return false;

            var candidate = new NativeHostReadinessProof
            {
                Session = expected,
                Transport = stateReceiverTransport,
                State = nativeStateReadiness,
                Time = TimeOfDay.me,
                Environment = EnvironmentEngine.me,
                WorldObjects = WorldMap.objs,
                WorldPoints = WorldMap.gd_points,
                LoadSync = GameLoadSync.Instance
            };
            if (!IsCurrentNativeHostReadinessProof(expected, candidate))
                return false;

            proof = candidate;
            return true;
        }

        /// <summary>
        /// Passive tail check for a previously captured readiness proof. It
        /// makes no native Steam or character queries, so callers can place it
        /// after all callback-capable validation and immediately before a write.
        /// </summary>
        internal bool IsCurrentNativeHostReadinessProof(
            ActorOperationSessionBinding expected,
            object proof)
        {
            NativeHostReadinessProof captured =
                proof as NativeHostReadinessProof;
            if (captured == null || expected == null ||
                !ReferenceEquals(captured.Session, expected) ||
                !ReferenceEquals(stateReceiverSession, expected) ||
                !ReferenceEquals(stateReceiverTransport, captured.Transport) ||
                !ReferenceEquals(SteamP2PManager.Instance, captured.Transport) ||
                !ReferenceEquals(nativeStateReadiness, captured.State) ||
                !HasSameNativeState(captured.State) ||
                !ReferenceEquals(captured.Time, TimeOfDay.me) ||
                !ReferenceEquals(captured.Environment, EnvironmentEngine.me) ||
                captured.WorldObjects == null ||
                !ReferenceEquals(captured.WorldObjects, WorldMap.objs) ||
                captured.WorldPoints == null ||
                !ReferenceEquals(captured.WorldPoints, WorldMap.gd_points) ||
                !ReferenceEquals(captured.LoadSync, GameLoadSync.Instance) ||
                captured.LoadSync?.IsWaitingForSync == true ||
                !MainGame.game_started || !IsOnlineCoopEnabled || !IsHost ||
                expected.Role != ActorOperationSessionRole.Host ||
                expected.LocalActorSteamId == 0UL ||
                expected.LocalActorSteamId != expected.HostSteamId ||
                !captured.Transport.IsStateReceiverSessionBound(expected))
            {
                return false;
            }

            // This is deliberately a passive tail check. The character
            // continuation is revalidated by the caller before reaching this
            // method; do not query Steam or resolve characters after the
            // captured native/world references have been checked.
            return ReferenceEquals(stateReceiverSession, expected) &&
                ReferenceEquals(nativeStateReadiness, captured.State) &&
                HasSameNativeState(captured.State) &&
                ReferenceEquals(captured.Time, TimeOfDay.me) &&
                ReferenceEquals(captured.Environment, EnvironmentEngine.me) &&
                ReferenceEquals(captured.WorldObjects, WorldMap.objs) &&
                ReferenceEquals(captured.WorldPoints, WorldMap.gd_points) &&
                ReferenceEquals(captured.LoadSync, GameLoadSync.Instance) &&
                captured.LoadSync?.IsWaitingForSync != true &&
                MainGame.game_started && IsOnlineCoopEnabled && IsHost &&
                captured.Transport.IsStateReceiverSessionBound(expected);
        }

        // ------------------------------------------------------------------------
        // The solo host. A host alone in its lobby keeps online co-op disabled and runs the
        // solo-host projection (see EnableSoloHostProjectionForNativeStartup). The native
        // completion marker is captured at the typed tail in either mode, so the same
        // marker object is the readiness evidence here; what differs is the mode check,
        // which pins the committed solo projection instead of the online host world. The
        // online methods above are unchanged and refuse a host in this mode.

        private bool IsNativeSoloHostReady(
            ActorOperationSessionBinding session, NativeStateReadiness state)
        {
            var time = TimeOfDay.me;
            var environment = EnvironmentEngine.me;
            var objects = WorldMap.objs;
            var points = WorldMap.gd_points;
            if (!ReferenceEquals(nativeStateReadiness, state) || !HasSameNativeState(state) ||
                !MainGame.game_started || Time.frameCount <= state.CompletedFrame ||
                !IsSoloHostProjectionActive ||
                session.Role != ActorOperationSessionRole.Host ||
                GameLoadSync.Instance?.IsWaitingForSync == true ||
                objects == null || points == null ||
                time == null || environment == null) return false;
            if (!SteamIdCharacterResolver.TryResume(state.LocalCharacter, out var local, out _) ||
                local.SteamId != session.LocalActorSteamId ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(local, out var player, out _) ||
                !ReferenceEquals(player, state.Player) || !IsStateReceiverSessionCurrent(session)) return false;
            return ReferenceEquals(nativeStateReadiness, state) && HasSameNativeState(state) &&
                MainGame.game_started && IsSoloHostProjectionActive &&
                GameLoadSync.Instance?.IsWaitingForSync != true &&
                ReferenceEquals(time, TimeOfDay.me) && ReferenceEquals(environment, EnvironmentEngine.me) &&
                ReferenceEquals(objects, WorldMap.objs) && ReferenceEquals(points, WorldMap.gd_points) &&
                SteamIdCharacterResolver.TryResume(state.LocalCharacter, out var resumed, out _) &&
                ReferenceEquals(local, resumed);
        }

        /// <summary>
        /// The solo twin of <see cref="IsCurrentNativeHostStateReady"/>: the host is past
        /// native world restoration for the exact actor-operation session, and the manager
        /// still holds the committed solo-host projection (online co-op not enabled).
        /// </summary>
        internal bool IsCurrentSoloNativeHostStateReady(
            ActorOperationSessionBinding expected)
        {
            if (expected == null ||
                expected.Role != ActorOperationSessionRole.Host ||
                expected.LocalActorSteamId == 0UL ||
                expected.LocalActorSteamId != expected.HostSteamId ||
                !IsSoloHostProjectionActive ||
                !ReferenceEquals(stateReceiverSession, expected) ||
                !ReferenceEquals(stateReceiverTransport, SteamP2PManager.Instance))
            {
                return false;
            }

            NativeStateReadiness state = nativeStateReadiness;
            if (state == null || !IsNativeSoloHostReady(expected, state))
                return false;

            return ReferenceEquals(nativeStateReadiness, state) &&
                ReferenceEquals(stateReceiverSession, expected) &&
                ReferenceEquals(stateReceiverTransport, SteamP2PManager.Instance) &&
                IsStateReceiverSessionCurrent(expected) &&
                HasSameNativeState(state) && MainGame.game_started &&
                IsSoloHostProjectionActive &&
                GameLoadSync.Instance?.IsWaitingForSync != true;
        }

        internal bool TryCaptureCurrentSoloNativeHostReadinessProof(
            ActorOperationSessionBinding expected,
            out object proof)
        {
            proof = null;
            if (!IsCurrentSoloNativeHostStateReady(expected))
                return false;

            var candidate = new NativeSoloHostReadinessProof
            {
                Session = expected,
                Transport = stateReceiverTransport,
                State = nativeStateReadiness,
                Time = TimeOfDay.me,
                Environment = EnvironmentEngine.me,
                WorldObjects = WorldMap.objs,
                WorldPoints = WorldMap.gd_points,
                LoadSync = GameLoadSync.Instance
            };
            if (!IsCurrentSoloNativeHostReadinessProof(expected, candidate))
                return false;

            proof = candidate;
            return true;
        }

        /// <summary>
        /// Passive tail check for a previously captured solo readiness proof. Like its
        /// online twin it makes no native Steam or character queries.
        /// </summary>
        internal bool IsCurrentSoloNativeHostReadinessProof(
            ActorOperationSessionBinding expected,
            object proof)
        {
            NativeSoloHostReadinessProof captured =
                proof as NativeSoloHostReadinessProof;
            if (captured == null || expected == null ||
                !ReferenceEquals(captured.Session, expected) ||
                !ReferenceEquals(stateReceiverSession, expected) ||
                !ReferenceEquals(stateReceiverTransport, captured.Transport) ||
                !ReferenceEquals(SteamP2PManager.Instance, captured.Transport) ||
                !ReferenceEquals(nativeStateReadiness, captured.State) ||
                !HasSameNativeState(captured.State) ||
                !ReferenceEquals(captured.Time, TimeOfDay.me) ||
                !ReferenceEquals(captured.Environment, EnvironmentEngine.me) ||
                captured.WorldObjects == null ||
                !ReferenceEquals(captured.WorldObjects, WorldMap.objs) ||
                captured.WorldPoints == null ||
                !ReferenceEquals(captured.WorldPoints, WorldMap.gd_points) ||
                !ReferenceEquals(captured.LoadSync, GameLoadSync.Instance) ||
                captured.LoadSync?.IsWaitingForSync == true ||
                !MainGame.game_started || !IsSoloHostProjectionActive ||
                expected.Role != ActorOperationSessionRole.Host ||
                expected.LocalActorSteamId == 0UL ||
                expected.LocalActorSteamId != expected.HostSteamId ||
                !captured.Transport.IsStateReceiverSessionBound(expected))
            {
                return false;
            }

            return ReferenceEquals(stateReceiverSession, expected) &&
                ReferenceEquals(nativeStateReadiness, captured.State) &&
                HasSameNativeState(captured.State) &&
                ReferenceEquals(captured.Time, TimeOfDay.me) &&
                ReferenceEquals(captured.Environment, EnvironmentEngine.me) &&
                ReferenceEquals(captured.WorldObjects, WorldMap.objs) &&
                ReferenceEquals(captured.WorldPoints, WorldMap.gd_points) &&
                ReferenceEquals(captured.LoadSync, GameLoadSync.Instance) &&
                captured.LoadSync?.IsWaitingForSync != true &&
                MainGame.game_started && IsSoloHostProjectionActive &&
                captured.Transport.IsStateReceiverSessionBound(expected);
        }

        // Capture the actual enabled/subscribed receivers, not merely singleton
        // existence or EnableAsClient's return value. Replacement mid-batch is a
        // different readiness proof and must not be adopted by the old dispatch.
        private object[] CaptureReadyStateReceivers()
        {
            var inventory = InventorySync.Instance;
            var weather = WeatherSync.Instance;
            var parity = PlayerParitySync.Instance;
            var craft = CraftSync.Instance;
            var tech = TechSync.Instance;
            var quest = QuestSync.Instance;
            var zone = ZoneNavSync.Instance;
            var worker = WorkerSync.Instance;
            var dungeon = DungeonSync.Instance;
            var wgo = SessionAuthorityConfig.EnableLiveWgoStateSync ? WGOStateSync.Instance : null;
            if (inventory?.IsStateReceiverReady != true || weather?.IsStateReceiverReady != true ||
                parity?.IsStateReceiverReady != true || craft?.IsStateReceiverReady != true ||
                tech?.IsStateReceiverReady != true || quest?.IsStateReceiverReady != true ||
                zone?.IsStateReceiverReady != true || worker?.IsStateReceiverReady != true ||
                dungeon?.IsStateReceiverReady != true ||
                (SessionAuthorityConfig.EnableLiveWgoStateSync && wgo?.IsStateReceiverReady != true))
                return null;
            return new object[] { inventory, weather, parity, craft, tech, quest, zone, worker, dungeon, wgo };
        }

        private bool AreSameReadyStateReceivers(object[] expected)
        {
            var current = CaptureReadyStateReceivers();
            if (expected == null || current == null || expected.Length != current.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (!ReferenceEquals(expected[i], current[i])) return false;
            return true;
        }

        // No native Steam identity queries follow the final receiver check.
        // Check local captured state again because a getter/callback may have
        // replaced the native world or revoked the character admission.
        private bool HasCurrentStateReceiverProof(ActorOperationSessionBinding session,
            NativeStateReadiness state, object[] receivers)
        {
            if (!AreSameReadyStateReceivers(receivers)) return false;
            return ReferenceEquals(stateReceiverSession, session) &&
                ReferenceEquals(nativeStateReadiness, state) && HasSameNativeState(state) &&
                ReferenceEquals(stateReceiverTransport, SteamP2PManager.Instance) &&
                MainGame.game_started && IsOnlineCoopEnabled &&
                IsHost == (session.Role == ActorOperationSessionRole.Host) &&
                GameLoadSync.Instance?.IsWaitingForSync != true &&
                TimeOfDay.me != null && EnvironmentEngine.me != null &&
                WorldMap.objs != null && WorldMap.gd_points != null &&
                SteamIdCharacterResolver.TryResume(state.LocalCharacter, out var local, out _) &&
                local.SteamId == session.LocalActorSteamId &&
                stateReceiverTransport != null && stateReceiverTransport.IsStateReceiverSessionBound(session) &&
                SameStateReceiverIdentities(receivers);
        }

        private static bool SameStateReceiverIdentities(object[] receivers) =>
            ReferenceEquals(receivers[0], InventorySync.Instance) &&
            ReferenceEquals(receivers[1], WeatherSync.Instance) &&
            ReferenceEquals(receivers[2], PlayerParitySync.Instance) &&
            ReferenceEquals(receivers[3], CraftSync.Instance) &&
            ReferenceEquals(receivers[4], TechSync.Instance) &&
            ReferenceEquals(receivers[5], QuestSync.Instance) &&
            ReferenceEquals(receivers[6], ZoneNavSync.Instance) &&
            ReferenceEquals(receivers[7], WorkerSync.Instance) &&
            ReferenceEquals(receivers[8], DungeonSync.Instance) &&
            (SessionAuthorityConfig.EnableLiveWgoStateSync
                ? ReferenceEquals(receivers[9], WGOStateSync.Instance)
                : receivers[9] == null);

        // Implemented by the production party-convergence partial. A reduced
        // coordinator harness keeps the previous admission path.
        partial void AttachPartyCheckpointExpectation(PendingStateReceiver pending);
        partial void TickPartyConvergence(NativeStateReadiness state,
            ActorOperationSessionBinding session, float now);
        partial void ResetPartyCheckpointConvergence();
        partial void RetirePartyCheckpointExpectation(ulong actor,
            PendingStateReceiver pending);

        private void OnStateReceiverReadyReceived(CSteamID sender, StateReceiverReady request)
        {
            var transport = SteamP2PManager.Instance;
            if (request == null || !request.EnsureEnvelopeCoverage() ||
                request.ActorSteamId != sender.m_SteamID || transport == null ||
                !transport.TryGetStateReceiverSession(out var binding)) return;
            // Session lookup can reenter. Do not reset/enroll coordinator state
            // from a request whose exact identity schema became unavailable.
            if (!request.EnsureEnvelopeCoverage() || binding.Role != ActorOperationSessionRole.Host ||
                !request.MatchesSession(binding)) return;
            EnsureStateReceiverSession(transport, binding);
            var session = stateReceiverSession;
            // A ready packet can arrive before Update prunes a departed peer.
            // Do not discard its only accepted request because of stale capacity.
            if (!PruneStateReceivers(session, request.EnsureEnvelopeCoverage)) return;
            if (!SteamIdCharacterResolver.TryResolve(sender, out var handle, out _) ||
                !SteamIdCharacterResolver.TryCapture(handle, out var continuation, out _) ||
                !IsStateReceiverPeerCurrent(session, sender, continuation) ||
                !ReferenceEquals(stateReceiverSession, session) || !request.EnsureEnvelopeCoverage()) return;
            if (pendingStateReceivers.TryGetValue(sender.m_SteamID, out var previous))
            {
                // First request per exact character admission wins. Duplicates or
                // alternate IDs cannot repeatedly force full-world snapshots.
                if (SteamIdCharacterResolver.TryResume(previous.Character, out var oldHandle, out _) &&
                    ReferenceEquals(handle, oldHandle)) return;
            }
            if (pendingStateReceivers.Count >= 3 && !pendingStateReceivers.ContainsKey(sender.m_SteamID))
                return;
            if (!request.EnsureEnvelopeCoverage() || !ReferenceEquals(stateReceiverSession, session)) return;
            pendingStateReceivers[sender.m_SteamID] = new PendingStateReceiver
                { Request = request, Character = continuation, EnrolledAt = Time.realtimeSinceStartup };
            // The pending entry above is new, so the tracked request starts
            // over with it even when the request id repeats: a new character
            // admission is the only way out of a failed lane. No callback
            // separates the two writes.
            baselineConvergence.Forget(sender.m_SteamID);
            baselineConvergence.Begin(sender.m_SteamID, request.LobbyId, request.HostSteamId,
                request.SessionEpoch, request.RequestId, RequiredBaselineLanes,
                OptionalRefreshLanes, OptionalRefreshWindows, Time.realtimeSinceStartup);
            // A new admitted peer should not wait behind idle maintenance.
            nextStateReceiverMaintenanceAt = 0f;
            // Last: the party attachment proves the peer's checkpoint admission,
            // which can run foreign code. Nothing is written after it here.
            AttachPartyCheckpointExpectation(pendingStateReceivers[sender.m_SteamID]);
        }

        private bool IsStateReceiverPeerCurrent(
            ActorOperationSessionBinding session, CSteamID peer, CharacterHandleContinuation continuation)
        {
            var lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                peer == CSteamID.Nil || peer.m_SteamID == session.LocalActorSteamId ||
                !lobby.IsPeerCompatibilityValidated(peer) ||
                !SteamIdCharacterResolver.TryResume(continuation, out var handle, out _) ||
                handle.SteamId != peer.m_SteamID) return false;
            int count = lobby.GetLobbyMemberCount();
            if (count < 1 || count > 4) return false;
            bool found = false;
            for (int i = 0; i < count; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobby.CurrentLobbyID, i) == peer) found = true;
            return found && IsStateReceiverSessionCurrent(session) &&
                ReferenceEquals(lobby, SteamLobbyManager.Instance) &&
                SteamIdCharacterResolver.TryResume(continuation, out var current, out _) &&
                ReferenceEquals(handle, current) && ReferenceEquals(stateReceiverSession, session);
        }

        private bool PruneStateReceivers(ActorOperationSessionBinding session, Func<bool> recordGuard = null)
        {
            foreach (var entry in new List<KeyValuePair<ulong, PendingStateReceiver>>(pendingStateReceivers))
            {
                bool peerCurrent = IsStateReceiverPeerCurrent(session,
                    new CSteamID(entry.Key), entry.Value.Character);
                if (recordGuard != null && !recordGuard()) return false;
                if (!peerCurrent)
                {
                    if (!ReferenceEquals(stateReceiverSession, session)) return false;
                    if (pendingStateReceivers.TryGetValue(entry.Key, out var current) &&
                        ReferenceEquals(current, entry.Value))
                    {
                        RetirePartyCheckpointExpectation(entry.Key, entry.Value);
                        pendingStateReceivers.Remove(entry.Key);
                        baselineConvergence.Forget(entry.Key);
                    }
                }
            }
            bool sessionBound = ReferenceEquals(stateReceiverSession, session) && stateReceiverTransport != null &&
                stateReceiverTransport.IsStateReceiverSessionBound(session);
            return sessionBound && (recordGuard == null || recordGuard());
        }

        private void TickStateReceiverReadiness()
        {
            if (tickingStateReceiverReadiness || stateReceiverSession == null) return;
            var currentRequest = nativeStateReadiness?.Request;
            if (!StateReceiverReady.EnsureRecordTypeCoverage() ||
                !StateBaselineMessage.EnsureRecordTypeCoverage() ||
                (currentRequest != null && !currentRequest.EnsureEnvelopeCoverage())) return;
            // Detect cheap native/transport replacement every frame. The cadence
            // caches no authorization: incoming requests/receipts and every
            // actual baseline operation still perform the complete live proof.
            bool sessionBoundNow = ReferenceEquals(stateReceiverTransport, SteamP2PManager.Instance) &&
                stateReceiverTransport != null && stateReceiverTransport.IsStateReceiverSessionBound(stateReceiverSession);
            if (!StateReceiverReady.EnsureRecordTypeCoverage() ||
                !StateBaselineMessage.EnsureRecordTypeCoverage() ||
                (currentRequest != null && !currentRequest.EnsureEnvelopeCoverage())) return;
            if (!sessionBoundNow ||
                (nativeStateReadiness != null && !HasSameNativeState(nativeStateReadiness)))
            {
                ResetStateReceiverReadiness();
                return;
            }
            if (nativeStateReadiness != null && Time.frameCount <= nativeStateReadiness.CompletedFrame)
                return;
            float now = Time.realtimeSinceStartup;
            if (now < nextStateReceiverMaintenanceAt) return;
            tickingStateReceiverReadiness = true;
            try
            {
                var session = stateReceiverSession;
                var state = nativeStateReadiness;
                bool sessionCurrent = IsStateReceiverSessionCurrent(session);
                if (!StateReceiverReady.EnsureRecordTypeCoverage() ||
                    !StateBaselineMessage.EnsureRecordTypeCoverage() ||
                    (state?.Request != null && !state.Request.EnsureEnvelopeCoverage())) return;
                if (!sessionCurrent)
                {
                    if (ReferenceEquals(stateReceiverSession, session)) ResetStateReceiverReadiness();
                    return;
                }
                if (state != null && !HasSameNativeState(state))
                {
                    ResetStateReceiverReadiness();
                    return;
                }
                // Prune departed/re-admitted peers even while native initialization
                // is unfinished. This queue has at most the three remote members.
                if (!PruneStateReceivers(session, () => StateReceiverReady.EnsureRecordTypeCoverage() &&
                    StateBaselineMessage.EnsureRecordTypeCoverage() &&
                    (state?.Request == null || state.Request.EnsureEnvelopeCoverage()))) return;
                if (!StateReceiverReady.EnsureRecordTypeCoverage() ||
                    !StateBaselineMessage.EnsureRecordTypeCoverage() ||
                    (state?.Request != null && !state.Request.EnsureEnvelopeCoverage())) return;
                // Telling a peer whose load failed to leave needs neither the host's
                // native state nor its receivers, so it runs before those checks.
                if (session.Role == ActorOperationSessionRole.Host)
                {
                    TickFailedPeerLoads(session, now);
                    if (!ReferenceEquals(stateReceiverSession, session)) return;
                    // The final convergence notice needs the same, and nothing of the host's
                    // native state: it only restates what the tracker already holds.
                    TickConvergenceNotices(session, now);
                    if (!ReferenceEquals(stateReceiverSession, session)) return;
                }
                TickPartyConvergence(state, session, now);
                if (!ReferenceEquals(stateReceiverSession, session)) return;
                if (state == null)
                {
                    nextStateReceiverMaintenanceAt = now + StateReceiverMaintenanceSeconds;
                    return;
                }
                if (session.Role == ActorOperationSessionRole.Client &&
                    !TickJoinerBaselineHold(session, state, now)) return;
                bool nativeReady = IsNativeReceiverReady(session, state);
                if (!StateReceiverReady.EnsureRecordTypeCoverage() ||
                    !StateBaselineMessage.EnsureRecordTypeCoverage() ||
                    (state.Request != null && !state.Request.EnsureEnvelopeCoverage())) return;
                if (!nativeReady)
                {
                    nextStateReceiverMaintenanceAt = now + StateReceiverMaintenanceSeconds;
                    return;
                }
                var receivers = CaptureReadyStateReceivers();
                bool receiverProof = receivers != null && IsNativeReceiverReady(session, state) &&
                    AreSameReadyStateReceivers(receivers);
                if (!StateReceiverReady.EnsureRecordTypeCoverage() ||
                    !StateBaselineMessage.EnsureRecordTypeCoverage() ||
                    (state.Request != null && !state.Request.EnsureEnvelopeCoverage())) return;
                if (!receiverProof)
                {
                    nextStateReceiverMaintenanceAt = now + StateReceiverMaintenanceSeconds;
                    return;
                }
                nextStateReceiverMaintenanceAt = now + StateReceiverMaintenanceSeconds;
                if (session.Role == ActorOperationSessionRole.Client)
                {
                    // An announced client reports the results of the refreshes it applied.
                    if (state.Announced) TickRefreshReceipts(session, state, receivers, now);
                    if (state.Announced || Time.realtimeSinceStartup < state.NextSendAt) return;
                    if (!StateReceiverReady.EnsureRecordTypeCoverage() ||
                        !StateBaselineMessage.EnsureRecordTypeCoverage() ||
                        (state.Request != null && !state.Request.EnsureEnvelopeCoverage())) return;
                    state.NextSendAt = Time.realtimeSinceStartup + StateReceiverRetrySeconds;
                    if (state.Request == null)
                    {
                        ulong requestId = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
                        if (!StateReceiverReady.TryCreate(session, requestId, out state.Request)) return;
                    }
                    if (!HasCurrentStateReceiverProof(session, state, receivers) ||
                        !StateReceiverReady.EnsureRecordTypeCoverage() ||
                        !StateBaselineMessage.EnsureRecordTypeCoverage() ||
                        !state.Request.EnsureEnvelopeCoverage()) return;
                    var transport = stateReceiverTransport;
                    bool accepted;
                    state.SendingReady = true;
                    try
                    {
                        accepted = transport.TrySendStateReceiverReady(state.Request,
                            () => HasCurrentStateReceiverProof(session, state, receivers));
                    }
                    finally { state.SendingReady = false; }
                    if (accepted && ReferenceEquals(nativeStateReadiness, state) &&
                        IsNativeReceiverReady(session, state) && HasCurrentStateReceiverProof(session, state, receivers) &&
                        StateReceiverReady.EnsureRecordTypeCoverage() &&
                        StateBaselineMessage.EnsureRecordTypeCoverage() && state.Request.EnsureEnvelopeCoverage())
                        state.Announced = true;
                    return;
                }
                foreach (var entry in new List<KeyValuePair<ulong, PendingStateReceiver>>(pendingStateReceivers))
                {
                    var pending = entry.Value;
                    // A peer whose load failed is asked to leave, not offered more.
                    if (pending.LoadFailed) continue;
                    if (!CanDispatchStateReceiver(session, state, receivers, pending)) return;
                    if (!pending.Dispatched && Time.realtimeSinceStartup >= pending.NextRefreshAt)
                        RequestStateBaselineRefresh(session, state, receivers, pending);
                    TickInitialBaseline(StateBaselineKind.InventorySnapshot, session, state, receivers, pending);
                    TickInitialBaseline(StateBaselineKind.ParitySnapshot, session, state, receivers, pending);
                    TickInitialBaseline(StateBaselineKind.CraftSnapshot, session, state, receivers, pending);
                    TickInitialBaseline(StateBaselineKind.TechnologySnapshot, session, state, receivers, pending);
                    TickInitialBaseline(StateBaselineKind.WorkerSnapshot, session, state, receivers, pending);
                    TickInitialBaseline(StateBaselineKind.WeatherSharedSnapshot, session, state, receivers, pending);
                    TickInitialBaseline(StateBaselineKind.QuestSharedSnapshot, session, state, receivers, pending);
                    TickInitialBaseline(StateBaselineKind.ZoneNavSharedSnapshot, session, state, receivers, pending);
                    TickInitialBaseline(StateBaselineKind.DungeonSavedSnapshot, session, state, receivers, pending);
                    // The optional refresh lanes follow the nine; none of them gates anything.
                    TickRefreshLane(StateBaselineKind.WorldObjectSnapshot, session, state, receivers, pending);
                    TickRefreshLane(StateBaselineKind.DlcRefugeeSnapshot, session, state, receivers, pending);
                    TickRefreshLane(StateBaselineKind.DlcTavernSnapshot, session, state, receivers, pending);
                }
            }
            finally { tickingStateReceiverReadiness = false; }
        }

        private bool CanDispatchStateReceiver(ActorOperationSessionBinding session,
            NativeStateReadiness state, object[] receivers, PendingStateReceiver pending)
        {
            if (!StateBaselineMessage.EnsureRecordTypeCoverage() || pending == null || pending.Request == null ||
                !pending.Request.EnsureEnvelopeCoverage() ||
                !pendingStateReceivers.TryGetValue(pending.Request.ActorSteamId, out var current) ||
                !ReferenceEquals(current, pending) ||
                !IsStateReceiverPeerCurrent(session, new CSteamID(pending.Request.ActorSteamId), pending.Character) ||
                !IsNativeReceiverReady(session, state) || !HasCurrentStateReceiverProof(session, state, receivers) ||
                !SteamIdCharacterResolver.TryResume(pending.Character, out var peer, out _) ||
                peer.SteamId != pending.Request.ActorSteamId) return false;
            // All native/character proofs above can invoke external callbacks.
            // Recheck the retained offer identity immediately before capture,
            // retry-timer, or dispatch bookkeeping follows this predicate.
            return StateBaselineMessage.EnsureRecordTypeCoverage() && pending.Request.EnsureEnvelopeCoverage() &&
                pendingStateReceivers.TryGetValue(pending.Request.ActorSteamId, out current) &&
                ReferenceEquals(current, pending) && ReferenceEquals(nativeStateReadiness, state) &&
                ReferenceEquals(stateReceiverSession, session);
        }

        private void RequestStateBaselineRefresh(ActorOperationSessionBinding session,
            NativeStateReadiness state, object[] receivers, PendingStateReceiver pending)
        {
            // These existing APIs broadcast; they may throttle or stage capture.
            // Targeted baseline transactions and per-subsystem applied ACKs are
            // deliberately NOT inferred from returning from these calls. Their
            // return is no convergence evidence either: the host's record and the
            // joining player's hold count only the receipted lanes. What these
            // calls broadcast is named by the sync components themselves, and
            // tracked by its own receipts as an optional lane (ConvergenceAck).
            var dlc = DLCSync.Instance;
            bool deferredDlcRefresh = false;
            bool deferredVisitorSend = false;
            Action[] requests =
            {
                () => { if (receivers[9] != null) ((WGOStateSync)receivers[9]).SendLocalSnapshot(force: true); },
                // DLC refresh: removing its per-frame send bug must not make unchanged
                // state invisible to a late joiner. This is a request, not a receipt.
                // Its applied receipt is required once the host has offered the
                // snapshot in this request (see TryRequireOfferedLane).
                () =>
                {
                    if (dlc?.IsStateReceiverReady != true || !ReferenceEquals(DLCSync.Instance, dlc)) return;
                    if (!CanDispatchStateReceiver(session, state, receivers, pending) ||
                        !ReferenceEquals(DLCSync.Instance, dlc))
                    {
                        deferredDlcRefresh = true;
                        return;
                    }
                    dlc.SendLocalSnapshot(force: true);
                },
                // Late-join tavern visitors (guide F3): the joiner's own copy of the visitor objects standing in the
                // tavern. The periodic world snapshot drops NPCs, so nothing else carries them. This sends only to the
                // peer being admitted, so members already in the session receive no frame; like the DLC refresh it is a
                // request and not a receipt, and it waits behind the same receiver proof.
                () =>
                {
                    var spawn = SpawnSync.Instance;
                    if (spawn?.IsStateReceiverReady != true || !ReferenceEquals(SpawnSync.Instance, spawn)) return;
                    if (!CanDispatchStateReceiver(session, state, receivers, pending) ||
                        !ReferenceEquals(SpawnSync.Instance, spawn))
                    {
                        deferredVisitorSend = true;
                        return;
                    }
                    spawn.SendLiveTavernVisitorsTo(new CSteamID(pending.Request.ActorSteamId),
                        () => ReferenceEquals(SpawnSync.Instance, spawn) &&
                              CanDispatchStateReceiver(session, state, receivers, pending));
                }
            };
            while (pending.NextBaseline < requests.Length)
            {
                if (!CanDispatchStateReceiver(session, state, receivers, pending)) return;
                // Reserve each invocation before callbacks; a temporarily lost
                // receiver proof can resume the remaining requests on a later
                // update. Returning from a request is not an applied baseline ACK.
                int index = pending.NextBaseline++;
                try
                {
                    requests[index]();
                    if (deferredDlcRefresh || deferredVisitorSend)
                    {
                        // A temporary proof loss is not a completed invocation.
                        // Resume this optional slot without replaying earlier ones.
                        pending.NextBaseline = index;
                        return;
                    }
                }
                catch (Exception ex)
                {
                    pending.NextBaseline = index;
                    pending.NextRefreshAt = Time.realtimeSinceStartup + StateReceiverRetrySeconds;
                    CoopMod.Logger.LogWarning("[StateReadiness] Initial baseline refresh failed: " + ex.Message);
                    return;
                }
            }
            if (CanDispatchStateReceiver(session, state, receivers, pending))
                pending.Dispatched = true;
        }
    }
}
