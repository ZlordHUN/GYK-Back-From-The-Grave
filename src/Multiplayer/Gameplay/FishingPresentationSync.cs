using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.UI;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Each fishing player publishes their presentation. Observers animate only that
    /// player's ghost and a passive copy of the minigame; FishingGUI gameplay remains
    /// exclusively on the initiating computer.
    /// </summary>
    [DefaultExecutionOrder(500)]
    public sealed class FishingPresentationSync : SyncBehaviour
    {
        public static FishingPresentationSync Instance => GetInstance<FishingPresentationSync>();
        private const float SendInterval = 0.05f;
        private const float RemoteTimeout = 3f;
        private static readonly FieldInfo DistanceField = AccessTools.Field(typeof(FishingGUI), "_throwing_distance_int");
        private static readonly FieldInfo SuccessField = AccessTools.Field(typeof(FishingGUI), "is_success_fishing");
        private static readonly FieldInfo FishField = AccessTools.Field(typeof(FishingGUI), "_fish");
        private static readonly FieldInfo AnimatorField = AccessTools.Field(typeof(CustomNetworkAnimatorSync), "_animator");

        private sealed class RemoteFishing
        {
            public FishingPresentationState State;
            public float ReceivedAt;
            public FishingSpectatorView View = new FishingSpectatorView();
            public FishingUiInterpolator Ui = new FishingUiInterpolator();
            public PlayerComponent Player;
            public WorldGameObject Actor;
            public SpriteRenderer FishRenderer;
            public SpriteRenderer FishShadowRenderer;
            public OnlineCoopManager Online;
            public SessionTarget Session;
            public uint AppliedSequence;
            public uint RenderGeneration;
            public bool HasApplied;
            public float OriginalScaleX;
            public Animator ControlledAnimator;
            public float OriginalAnimatorSpeed;
            public string FishIcon = string.Empty;
            public float NextProgressLogAt;
        }

        private sealed class SessionTarget
        {
            internal SessionTarget(SteamP2PManager manager, SteamLobbyManager lobby,
                OnlineCoopManager online, CSteamID lobbyId, ActorOperationSessionBinding binding)
            {
                Manager = manager;
                Lobby = lobby;
                Online = online;
                LobbyId = lobbyId;
                Binding = binding;
            }

            internal SteamP2PManager Manager { get; }
            internal SteamLobbyManager Lobby { get; }
            internal OnlineCoopManager Online { get; }
            internal CSteamID LobbyId { get; }
            internal ActorOperationSessionBinding Binding { get; }

            internal bool Matches(SteamP2PManager manager, SteamLobbyManager lobby,
                OnlineCoopManager online, CSteamID lobbyId, ActorOperationSessionBinding binding) =>
                ReferenceEquals(Manager, manager) && ReferenceEquals(Lobby, lobby) &&
                ReferenceEquals(Online, online) && LobbyId == lobbyId &&
                ReferenceEquals(Binding, binding);
        }

        private struct FishingCursor
        {
            internal ulong Incarnation;
            internal uint Sequence;
            internal PoseStamp Pose;
        }

        private struct RemoteCleanup
        {
            internal ulong PeerId;
            internal RemoteFishing Remote;
            internal FishingPresentationState State;
            internal PlayerComponent Player;
            internal WorldGameObject Actor;
            internal OnlineCoopManager Online;
            internal SessionTarget Session;
            internal SpriteRenderer FishRenderer;
            internal SpriteRenderer FishShadowRenderer;
            internal FishingSpectatorView View;
            internal Animator ControlledAnimator;
            internal float OriginalScaleX;
            internal float OriginalAnimatorSpeed;
            internal uint RenderGeneration;
            internal string Reason;
            internal float Age;
        }

        private readonly Dictionary<ulong, RemoteFishing> remotes = new Dictionary<ulong, RemoteFishing>();
        // Per sender: the incarnation the last accepted frame came from, its sequence and its pose.
        // A new incarnation starts a new sequence, so a restarted peer is not refused as stale.
        private readonly Dictionary<ulong, FishingCursor> lastSequences = new Dictionary<ulong, FishingCursor>();
        private readonly List<RemoteCleanup> expired = new List<RemoteCleanup>();
        private readonly List<RemoteCleanup> remoteSnapshot = new List<RemoteCleanup>();
        private readonly List<RemoteCleanup> cleanupSnapshot = new List<RemoteCleanup>();
        private SessionTarget currentSessionTarget;
        private FishingPresentationState lastLocal;
        private float nextSendAt;
        private uint localSequence;
        private uint localPoseSequence;
        private float nextErrorLogAt;
        private float nextLocalProgressLogAt;
        private bool isUpdating;
        private bool isClearingRemotes;
        private bool clearRemotesRequested;
        protected override string LogPrefix => "[FishingPresentation]";

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance == null) return;
            SteamP2PManager.Instance.OnFishingPresentationReceived -= Receive;
            SteamP2PManager.Instance.OnFishingPresentationReceived += Receive;
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
                SteamP2PManager.Instance.OnFishingPresentationReceived -= Receive;
            ClearRemotes();
        }

        protected override void OnSyncEnabled()
        {
            lastLocal = null;
            nextSendAt = 0f;
            nextLocalProgressLogAt = 0f;
            localSequence = 0;
            localPoseSequence = 0;
            currentSessionTarget = null;
            lastSequences.Clear();
            ClearRemotes();
        }

        protected override void OnSyncDisabled()
        {
            lastLocal = null;
            currentSessionTarget = null;
            lastSequences.Clear();
            ClearRemotes();
        }

        internal bool IsRemoteFishing(CSteamID peer)
        {
            return FishingPresentationCodec.EnsureWireFieldCoverage() && IsSyncEnabled && IsOnline &&
                remotes.TryGetValue(peer.m_SteamID, out RemoteFishing remote) &&
                Time.realtimeSinceStartup - remote.ReceivedAt <= RemoteTimeout;
        }

        /// <summary>
        /// Read-only: the sender incarnation, pose counter and owner kind of the
        /// last frame accepted from a peer. Nothing is reserved or changed.
        /// </summary>
        internal bool TryGetLastAcceptedPose(ulong peerSteamId, out ulong incarnation, out uint poseSequence,
            out byte ownerKind)
        {
            incarnation = 0UL;
            poseSequence = 0U;
            ownerKind = 0;
            if (!lastSequences.TryGetValue(peerSteamId, out FishingCursor cursor)) return false;
            incarnation = cursor.Incarnation;
            poseSequence = cursor.Pose.PoseSequence;
            ownerKind = (byte)cursor.Pose.OwnerKind;
            return true;
        }

        /// <summary>
        /// Read-only: the full pose stamp (incarnation, action sequence, pose
        /// counter and owner) of the last frame accepted from a peer, for the
        /// arbiter's claim. Nothing is reserved or changed.
        /// </summary>
        internal bool TryGetLastAcceptedStamp(ulong peerSteamId, out PoseStamp stamp)
        {
            stamp = PoseStamp.Unknown;
            if (!lastSequences.TryGetValue(peerSteamId, out FishingCursor cursor)) return false;
            stamp = cursor.Pose;
            return true;
        }

        internal void OnPeerLeftLobby(CSteamID peer)
        {
            // A restarted peer begins a new sequence. Ordinary stops keep their
            // tombstone, but an authenticated lobby departure ends that session.
            // Retire before cleanup invokes native/log callbacks so a reentrant
            // successor sample can install its own cursor without being erased.
            lastSequences.Remove(peer.m_SteamID);
            RemoveRemote(peer.m_SteamID, "peer left lobby");
        }

        private void LateUpdate()
        {
            if (!IsSyncEnabled || !IsOnline || isUpdating) return;
            isUpdating = true;
            try
            {
                if (!HasActiveLocalFishing() && lastLocal?.Active != true && remotes.Count == 0)
                    return;
                bool covered = FishingPresentationCodec.EnsureWireFieldCoverage();
                bool hasSession = TryCaptureSession(out SessionTarget session);
                if (covered && hasSession)
                    PublishLocal(session);

                float now = Time.realtimeSinceStartup;
                expired.Clear();
                remoteSnapshot.Clear();
                foreach (var pair in remotes)
                    QueueRemoteSnapshot(pair.Key, pair.Value);
                foreach (RemoteCleanup snapshot in remoteSnapshot)
                {
                    RemoteFishing remote = snapshot.Remote;
                    FishingPresentationState state = snapshot.State;
                    if (!IsCurrentRemoteIdentity(snapshot.PeerId, remote, state))
                        continue;
                    if (!covered || !hasSession)
                    {
                        QueueRemoteCleanup(snapshot.PeerId, remote, state,
                            covered ? "session unavailable" : "presentation schema unavailable", now);
                        continue;
                    }

                    CSteamID sender = new CSteamID(snapshot.PeerId);
                    if (!MainGame.game_started || now - remote.ReceivedAt > RemoteTimeout)
                    {
                        QueueRemoteCleanup(snapshot.PeerId, remote, state,
                            now - remote.ReceivedAt > RemoteTimeout ? "snapshot timeout" : "world unavailable", now);
                        continue;
                    }
                    if (!IsCurrentSession(session))
                    {
                        QueueRemoteCleanup(snapshot.PeerId, remote, state, "session changed", now);
                        continue;
                    }
                    bool member = session.Online.IsRemotePlayer(sender);
                    if (!member || !IsCurrentSession(session) ||
                        !IsCurrentRemoteIdentity(snapshot.PeerId, remote, state))
                    {
                        QueueRemoteCleanup(snapshot.PeerId, remote, state,
                            member ? "session or retained state changed" : "world/peer unavailable", now);
                        continue;
                    }
                    if (!RenderRemote(sender, remote, session, state))
                        QueueRemoteCleanup(snapshot.PeerId, remote, state,
                            "render target or presentation schema changed", now);
                }
                foreach (RemoteCleanup cleanup in expired)
                {
                    if (!IsCurrentRemoteIdentity(cleanup.PeerId, cleanup.Remote, cleanup.State))
                        continue;
                    if (cleanup.Reason == "snapshot timeout" && MainGame.game_started)
                        CoopMod.Logger.LogWarning($"{LogPrefix} Remote {cleanup.PeerId} timed out after {cleanup.Age:F2}s without a snapshot (sequence={cleanup.State?.Sequence}, phase={(FishingGUI.FishingState)(cleanup.State?.Phase ?? 0)})");
                    if (IsCurrentRemoteIdentity(cleanup.PeerId, cleanup.Remote, cleanup.State))
                        RemoveRemote(cleanup.PeerId, cleanup.Reason, cleanup.Remote, cleanup);
                }
            }
            catch (Exception ex)
            {
                if (Time.realtimeSinceStartup >= nextErrorLogAt)
                {
                    nextErrorLogAt = Time.realtimeSinceStartup + 5f;
                    CoopMod.Logger.LogWarning($"{LogPrefix} Presentation update failed: {ex}");
                }
            }
            finally
            {
                isUpdating = false;
            }
        }

        private void PublishLocal(SessionTarget session)
        {
            if (!FishingPresentationCodec.EnsureWireFieldCoverage() || !IsCurrentSession(session)) return;
            MainGame main = MainGame.me;
            WorldGameObject actor = main?.player;
            GUIElements guiElements = GUIElements.me;
            FishingGUI gui = guiElements?.fishing;
            bool active = MainGame.game_started && actor != null &&
                gui != null && gui.is_shown && gui.gameObject.activeInHierarchy &&
                gui.state != FishingGUI.FishingState.None;
            if (!active)
            {
                if (lastLocal?.Active == true)
                    Send(new FishingPresentationState(), true, session, main, actor, guiElements, gui);
                return;
            }

            var state = new FishingPresentationState
            {
                Active = true,
                Phase = (byte)gui.state,
                FacingRight = gui.is_to_right,
                // Only the committed cast distance is public. The live depth picker
                // and bait/depth selection widgets never leave the owner's GUI.
                Distance = gui.state >= FishingGUI.FishingState.WaitingForBite
                    ? (byte)Mathf.Clamp((int)(DistanceField?.GetValue(gui) ?? 0), 0, 3) : (byte)0,
                CanTakeOut = gui.can_take_out,
                Success = gui.state == FishingGUI.FishingState.TakingOut &&
                    (bool)(SuccessField?.GetValue(gui) ?? false)
            };
            if (state.Success)
                state.FishItemId = (FishField?.GetValue(gui) as Item)?.id ?? string.Empty;

            if (gui.state == FishingGUI.FishingState.Pulling && gui.process_back != null)
            {
                float height = Mathf.Max(1f, gui.process_back.height);
                state.RodPosition = gui.fishing_rod != null ? gui.fishing_rod.transform.localPosition.y / height : 0f;
                state.RodSize = gui.fishing_rod != null ? gui.fishing_rod.height / height : 0f;
                state.FishPosition = gui.fish_tf != null ? gui.fish_tf.localPosition.y / height : 0f;
                state.Progress = gui.progress_bar != null ? gui.progress_bar.value : 0f;
            }

            Animator animator = GetAnimator(actor);
            if (animator != null && animator.isActiveAndEnabled && animator.runtimeAnimatorController != null)
            {
                // Publish the pose actually playing, not a queued transition target.
                AnimatorStateInfo info = animator.GetCurrentAnimatorStateInfo(0);
                state.AnimationHash = info.fullPathHash;
                state.AnimationTime = Mathf.Max(0f, info.normalizedTime);
                state.AnimationLength = Mathf.Clamp(info.length, 0f, 120f);
                state.AnimationSpeed = Mathf.Clamp(animator.speed * info.speed * info.speedMultiplier, 0f, 10f);
            }

            bool changedPhase = lastLocal == null || !lastLocal.Active ||
                lastLocal.Phase != state.Phase || lastLocal.AnimationHash != state.AnimationHash ||
                lastLocal.CanTakeOut != state.CanTakeOut || lastLocal.Success != state.Success;
            if (changedPhase || Time.realtimeSinceStartup >= nextSendAt)
            {
                if (!IsCurrentLocalCapture(session, main, actor, guiElements, gui)) return;
                Send(state, changedPhase, session, main, actor, guiElements, gui);
            }
        }

        private static bool HasActiveLocalFishing()
        {
            MainGame main = MainGame.me;
            FishingGUI gui = GUIElements.me?.fishing;
            return MainGame.game_started && main?.player != null && gui != null && gui.is_shown &&
                gui.gameObject.activeInHierarchy && gui.state != FishingGUI.FishingState.None;
        }

        private void Send(FishingPresentationState state, bool reliable, SessionTarget session,
            MainGame main, WorldGameObject actor, GUIElements guiElements, FishingGUI gui)
        {
            if (!FishingPresentationCodec.EnsureWireFieldCoverage() || !IsCurrentSession(session)) return;
            state.Sequence = unchecked(localSequence + 1);
            state.PoseSequence = unchecked(localPoseSequence + 1);
            state.ActionSequence = session.Manager.CurrentLocalActionSequence();
            state.OwnerKind = FishingPresentationCodec.OwnerKindFishing;
            byte[] payload = FishingPresentationCodec.Serialize(state);
            if (payload == null || !IsCurrentSession(session) ||
                !IsCurrentLocalCapture(session, main, actor, guiElements, gui)) return;
            localSequence = state.Sequence;
            localPoseSequence = state.PoseSequence;
            session.Manager.BroadcastFishingPresentation(payload, reliable);
            if (!IsCurrentSession(session) ||
                !IsCurrentLocalCapture(session, main, actor, guiElements, gui) ||
                localSequence != state.Sequence) return;
            if (lastLocal == null || lastLocal.Phase != state.Phase || lastLocal.Active != state.Active)
                CoopMod.Logger.LogInfo($"{LogPrefix} Local phase={(FishingGUI.FishingState)state.Phase}, active={state.Active}");
            if (!IsCurrentSession(session) ||
                !IsCurrentLocalCapture(session, main, actor, guiElements, gui) ||
                localSequence != state.Sequence) return;
            if (state.Phase == (byte)FishingGUI.FishingState.Pulling &&
                (lastLocal?.Phase != state.Phase || Time.realtimeSinceStartup >= nextLocalProgressLogAt))
            {
                nextLocalProgressLogAt = Time.realtimeSinceStartup + 1f;
                LogProgress("Local", state);
            }
            if (!IsCurrentSession(session) ||
                !IsCurrentLocalCapture(session, main, actor, guiElements, gui) ||
                localSequence != state.Sequence) return;
            lastLocal = state;
            // Advance the scheduled tick instead of adding an interval to each
            // late frame (which turns a 20 Hz target into roughly 16 Hz at 60 fps).
            nextSendAt += SendInterval;
            if (reliable || nextSendAt <= Time.realtimeSinceStartup)
                nextSendAt = Time.realtimeSinceStartup + SendInterval;
        }

        private void Receive(CSteamID sender, byte[] payload)
        {
            if (!FishingPresentationCodec.EnsureWireFieldCoverage() ||
                !TryCaptureSession(out SessionTarget session) ||
                !IsCurrentPeer(session, sender) ||
                session.Lobby.IsPeerCompatibilityValidated(sender) != true ||
                !IsCurrentSession(session) ||
                !FishingPresentationCodec.TryDeserialize(payload, out FishingPresentationState state))
                return;
            if (!IsCurrentPeer(session, sender) ||
                session.Lobby.IsPeerCompatibilityValidated(sender) != true ||
                !IsCurrentSession(session))
                return;
            // The sender incarnation comes from the transport, never from the frame. Without a
            // proven incarnation the frame cannot be ordered, so it is refused.
            ulong incarnation = session.Manager.GetRemoteSessionIncarnation(sender.m_SteamID, out _);
            if (incarnation == 0UL) return;
            PoseStamp pose = PoseStamp.At(incarnation, state.ActionSequence, state.PoseSequence,
                PresentationOwner.Fishing);
            if (lastSequences.TryGetValue(sender.m_SteamID, out FishingCursor previous) &&
                previous.Incarnation == incarnation)
            {
                if (unchecked((int)(state.Sequence - previous.Sequence)) <= 0) return;
                if (!PoseStamp.IsPoseNotOlder(previous.Pose, pose)) return;
            }
            // Keep the stop sequence after removing a view: late unreliable frames
            // must never resurrect a minigame that has already ended.
            var cursor = new FishingCursor { Incarnation = incarnation, Sequence = state.Sequence, Pose = pose };
            lastSequences[sender.m_SteamID] = cursor;
            if (!state.Active)
            {
                RemoveRemote(sender.m_SteamID, "owner stopped");
                return;
            }
            if (!remotes.TryGetValue(sender.m_SteamID, out RemoteFishing remote))
            {
                remote = new RemoteFishing();
                remotes.Add(sender.m_SteamID, remote);
            }
            FishingPresentationState priorState = remote.State;
            if (priorState == null || priorState.Phase != state.Phase)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Remote {sender} phase={(FishingGUI.FishingState)state.Phase}");
                if (!IsCurrentAcceptedPresentation(session, sender, remote, priorState, state.Sequence))
                    return;
                remote.NextProgressLogAt = 0f;
                remote.Ui.Reset();
            }
            if (!IsCurrentAcceptedPresentation(session, sender, remote, priorState, state.Sequence))
                return;
            remote.State = state;
            remote.ReceivedAt = Time.realtimeSinceStartup;
            if (state.Phase == (byte)FishingGUI.FishingState.Pulling)
                remote.Ui.Push(remote.ReceivedAt, GetUiFrame(state));
            if (!IsCurrentAcceptedPresentation(session, sender, remote, state, state.Sequence))
                return;
            if (state.Phase == (byte)FishingGUI.FishingState.Pulling &&
                remote.ReceivedAt >= remote.NextProgressLogAt)
            {
                remote.NextProgressLogAt = remote.ReceivedAt + 1f;
                LogProgress($"Remote {sender}", state);
            }
        }

        private bool TryCaptureSession(out SessionTarget session)
        {
            session = null;
            SteamP2PManager manager = SteamP2PManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            CSteamID lobbyId = lobby?.CurrentLobbyID ?? CSteamID.Nil;
            if (manager == null || lobby == null || online == null || lobbyId == CSteamID.Nil ||
                !lobby.IsInLobby || !online.IsOnlineCoopEnabled || !MainGame.game_started ||
                !IsSyncEnabled || !manager.TryGetStateReceiverSession(out ActorOperationSessionBinding binding))
                return false;
            session = currentSessionTarget;
            if (session == null || !session.Matches(manager, lobby, online, lobbyId, binding))
                session = new SessionTarget(manager, lobby, online, lobbyId, binding);
            if (!IsCurrentSession(session))
            {
                session = null;
                return false;
            }
            if (!ReferenceEquals(currentSessionTarget, session))
            {
                // A new captured context cannot inherit another session's stop
                // tombstones or retained remote presentation.
                currentSessionTarget = session;
                lastSequences.Clear();
                lastLocal = null;
                nextSendAt = 0f;
                ClearRemotes();
                if (!IsCurrentSession(session) || !ReferenceEquals(currentSessionTarget, session))
                {
                    session = null;
                    return false;
                }
            }
            return IsCurrentSession(session);
        }

        private bool IsCurrentSession(SessionTarget session)
        {
            return session != null && IsSyncEnabled && isActiveAndEnabled && MainGame.game_started &&
                ReferenceEquals(SteamP2PManager.Instance, session.Manager) &&
                ReferenceEquals(SteamLobbyManager.Instance, session.Lobby) &&
                ReferenceEquals(OnlineCoopManager.Instance, session.Online) &&
                session.Lobby.IsInLobby && session.Lobby.CurrentLobbyID == session.LobbyId &&
                session.LobbyId != CSteamID.Nil && session.Online.IsOnlineCoopEnabled &&
                session.Manager.IsStateReceiverSessionBound(session.Binding);
        }

        private bool IsCurrentLocalCapture(SessionTarget session, MainGame main,
            WorldGameObject actor, GUIElements guiElements, FishingGUI gui)
        {
            return FishingPresentationCodec.EnsureWireFieldCoverage() && IsCurrentSession(session) &&
                ReferenceEquals(MainGame.me, main) && ReferenceEquals(main?.player, actor) &&
                ReferenceEquals(GUIElements.me, guiElements) &&
                ReferenceEquals(guiElements?.fishing, gui);
        }

        private bool IsCurrentPeer(SessionTarget session, CSteamID sender)
        {
            if (!IsCurrentSession(session)) return false;
            bool remote = session.Online.IsRemotePlayer(sender);
            return remote && IsCurrentSession(session) &&
                FishingPresentationCodec.EnsureWireFieldCoverage();
        }

        private bool IsCurrentAcceptedPresentation(SessionTarget session, CSteamID sender,
            RemoteFishing remote, FishingPresentationState expectedState, uint expectedSequence)
        {
            if (!IsCurrentPeer(session, sender) ||
                !IsCurrentRemoteIdentity(sender.m_SteamID, remote, expectedState) ||
                !lastSequences.TryGetValue(sender.m_SteamID, out FishingCursor accepted) ||
                accepted.Sequence != expectedSequence)
                return false;
            return IsCurrentSession(session) &&
                IsCurrentRemoteIdentity(sender.m_SteamID, remote, expectedState) &&
                lastSequences.TryGetValue(sender.m_SteamID, out accepted) &&
                accepted.Sequence == expectedSequence;
        }

        private bool IsCurrentRemoteIdentity(ulong peerId, RemoteFishing remote,
            FishingPresentationState state)
        {
            return remote != null &&
                ReferenceEquals(remote.State, state) && remotes.TryGetValue(peerId, out RemoteFishing retained) &&
                ReferenceEquals(retained, remote) && ReferenceEquals(retained.State, state);
        }

        private bool IsCurrentRemote(SessionTarget session, CSteamID sender,
            RemoteFishing remote, FishingPresentationState state)
        {
            if (!FishingPresentationCodec.EnsureWireFieldCoverage() ||
                !IsCurrentRemoteIdentity(sender.m_SteamID, remote, state) ||
                !IsCurrentPeer(session, sender))
                return false;
            return IsCurrentSession(session) && IsCurrentRemoteIdentity(sender.m_SteamID, remote, state);
        }

        private bool IsCurrentRenderTarget(SessionTarget session, CSteamID sender,
            RemoteFishing remote, FishingPresentationState state, PlayerComponent player,
            WorldGameObject actor)
        {
            if (!FishingPresentationCodec.EnsureWireFieldCoverage() || player == null || actor == null ||
                !ReferenceEquals(player.wgo, actor) ||
                !ReferenceEquals(remote.Player, player) || !ReferenceEquals(remote.Actor, actor) ||
                !ReferenceEquals(remote.FishRenderer, player.fish) ||
                !ReferenceEquals(remote.FishShadowRenderer, player.fishadow) ||
                !ReferenceEquals(remote.Online, session.Online) || !ReferenceEquals(remote.Session, session) ||
                !IsCurrentRemote(session, sender, remote, state))
                return false;
            bool compatible = session.Lobby.IsPeerCompatibilityValidated(sender);
            if (!compatible || !IsCurrentRemote(session, sender, remote, state))
                return false;
            PlayerComponent mappedPlayer = session.Online.GetRemotePlayerComponent(sender);
            return ReferenceEquals(mappedPlayer, player) && ReferenceEquals(player.wgo, actor) &&
                IsCurrentRemote(session, sender, remote, state) &&
                ReferenceEquals(session.Online.GetRemotePlayerComponent(sender), player) &&
                ReferenceEquals(player.wgo, actor) && ReferenceEquals(player.fish, remote.FishRenderer) &&
                ReferenceEquals(player.fishadow, remote.FishShadowRenderer) &&
                IsCurrentRemoteIdentity(sender.m_SteamID, remote, state) &&
                FishingPresentationCodec.EnsureWireFieldCoverage();
        }

        private void QueueRemoteSnapshot(ulong peerId, RemoteFishing remote)
        {
            remoteSnapshot.Add(CaptureRemoteCleanup(peerId, remote));
        }

        private void QueueRemoteCleanup(ulong peerId, RemoteFishing remote,
            FishingPresentationState state, string reason, float now)
        {
            RemoteCleanup cleanup = CaptureRemoteCleanup(peerId, remote);
            cleanup.State = state;
            cleanup.Reason = reason;
            cleanup.Age = remote == null ? 0f : now - remote.ReceivedAt;
            expired.Add(cleanup);
        }

        private static RemoteCleanup CaptureRemoteCleanup(ulong peerId, RemoteFishing remote)
        {
            return new RemoteCleanup
            {
                PeerId = peerId,
                Remote = remote,
                State = remote?.State,
                Player = remote?.Player,
                Actor = remote?.Actor,
                Online = remote?.Online,
                Session = remote?.Session,
                FishRenderer = remote?.FishRenderer,
                FishShadowRenderer = remote?.FishShadowRenderer,
                View = remote?.View,
                ControlledAnimator = remote?.ControlledAnimator,
                OriginalScaleX = remote?.OriginalScaleX ?? 0f,
                OriginalAnimatorSpeed = remote?.OriginalAnimatorSpeed ?? 1f,
                RenderGeneration = remote?.RenderGeneration ?? 0u
            };
        }

        private static void LogProgress(string owner, FishingPresentationState state)
        {
            CoopMod.Logger.LogInfo($"[FishingPresentation] {owner} sample sequence={state.Sequence}, rod={state.RodPosition:F3}, fish={state.FishPosition:F3}, progress={state.Progress:F3}");
        }

        private static FishingUiFrame GetUiFrame(FishingPresentationState state)
        {
            return new FishingUiFrame
            {
                RodPosition = state.RodPosition,
                FishPosition = state.FishPosition,
                RodSize = state.RodSize,
                Progress = state.Progress
            };
        }

        private static Animator GetAnimator(WorldGameObject actor)
        {
            CustomNetworkAnimatorSync wrapper = actor?.components?.animator;
            return wrapper != null ? AnimatorField?.GetValue(wrapper) as Animator : null;
        }

        private bool RenderRemote(CSteamID sender, RemoteFishing remote, SessionTarget session,
            FishingPresentationState state)
        {
            if (!FishingPresentationCodec.EnsureWireFieldCoverage() ||
                !IsCurrentRemote(session, sender, remote, state))
                return false;

            uint renderGeneration = unchecked(remote.RenderGeneration + 1);
            remote.RenderGeneration = renderGeneration;
            FishingSpectatorView view = remote.View;

            PlayerComponent player = session.Online.GetRemotePlayerComponent(sender);
            if (!IsCurrentRemote(session, sender, remote, state))
                return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
            bool compatible = session.Lobby.IsPeerCompatibilityValidated(sender);
            if (!compatible || !IsCurrentRemote(session, sender, remote, state))
                return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
            WorldGameObject actor = player?.wgo;
            if (player == null || actor == null || !ReferenceEquals(player.wgo, actor) ||
                !ReferenceEquals(session.Online.GetRemotePlayerComponent(sender), player) ||
                !IsCurrentRemote(session, sender, remote, state))
            {
                // Avatar creation can lag an authenticated sample. Keep the
                // receiver state but clean up anything from its previous avatar.
                AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                return IsCurrentRemote(session, sender, remote, state);
            }
            if (!ReferenceEquals(session.Online.GetRemotePlayerComponent(sender), player) ||
                !ReferenceEquals(player.wgo, actor) || !IsCurrentRemote(session, sender, remote, state))
                return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);

            if (!ReferenceEquals(remote.Player, player) || !ReferenceEquals(remote.Actor, actor) ||
                !ReferenceEquals(remote.FishRenderer, player.fish) ||
                !ReferenceEquals(remote.FishShadowRenderer, player.fishadow) ||
                !ReferenceEquals(remote.Online, session.Online) || !ReferenceEquals(remote.Session, session))
            {
                RestoreAnimator(remote);
                if (!IsCurrentRemote(session, sender, remote, state) ||
                    !ReferenceEquals(session.Online.GetRemotePlayerComponent(sender), player) ||
                    !ReferenceEquals(player.wgo, actor) || !IsCurrentRemote(session, sender, remote, state))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                RestoreRemoteActorVisuals(CaptureRemoteCleanup(sender.m_SteamID, remote));
                if (!IsCurrentRemote(session, sender, remote, state) ||
                    !ReferenceEquals(session.Online.GetRemotePlayerComponent(sender), player) ||
                    !ReferenceEquals(player.wgo, actor) || !IsCurrentRemote(session, sender, remote, state))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                SpriteRenderer fishRenderer = player.fish;
                SpriteRenderer fishShadowRenderer = player.fishadow;
                if (!IsCurrentRemote(session, sender, remote, state) ||
                    !ReferenceEquals(session.Online.GetRemotePlayerComponent(sender), player) ||
                    !ReferenceEquals(player.wgo, actor) || !ReferenceEquals(player.fish, fishRenderer) ||
                    !ReferenceEquals(player.fishadow, fishShadowRenderer) ||
                    !IsCurrentRemote(session, sender, remote, state))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                remote.Player = player;
                remote.Actor = actor;
                remote.FishRenderer = fishRenderer;
                remote.FishShadowRenderer = fishShadowRenderer;
                remote.Online = session.Online;
                remote.Session = session;
                remote.OriginalScaleX = actor.transform.localScale.x;
                remote.FishIcon = string.Empty;
                remote.HasApplied = false;
                remote.Ui.Reset();
                if (state.Phase == (byte)FishingGUI.FishingState.Pulling)
                    remote.Ui.Push(remote.ReceivedAt, GetUiFrame(state));
            }

            if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
            if (!actor.gameObject.activeInHierarchy)
            {
                AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                return IsCurrentRenderTarget(session, sender, remote, state, player, actor);
            }

            BaseCharacterComponent character = actor.components?.character;
            if (character != null && character.anim_state != CharAnimState.Fishing)
            {
                character.SetAnimationState(CharAnimState.Fishing, ItemDefinition.ItemType.None);
                if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor) ||
                    !ReferenceEquals(actor.components?.character, character))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
            }
            if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
            Vector3 scale = actor.transform.localScale;
            scale.x = Mathf.Abs(remote.OriginalScaleX) * (state.FacingRight ? -1f : 1f);
            actor.transform.localScale = scale;
            if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);

            CustomNetworkAnimatorSync wrapper = actor.components?.animator;
            Animator animator = GetAnimator(actor);
            bool newSample = !remote.HasApplied || remote.AppliedSequence != state.Sequence;
            if (animator != null && animator.isActiveAndEnabled && animator.runtimeAnimatorController != null &&
                wrapper != null)
            {
                wrapper.SetInteger("global_state", (int)CharAnimState.Fishing);
                if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor) ||
                    !ReferenceEquals(actor.components?.animator, wrapper) ||
                    !ReferenceEquals(GetAnimator(actor), animator))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                wrapper.SetInteger("fishing_state", state.Phase);
                if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor) ||
                    !ReferenceEquals(actor.components?.animator, wrapper) ||
                    !ReferenceEquals(GetAnimator(actor), animator))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                wrapper.SetFloat("fishing_distance", state.Distance);
                if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor) ||
                    !ReferenceEquals(actor.components?.animator, wrapper) ||
                    !ReferenceEquals(GetAnimator(actor), animator))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);

                bool hasState = state.AnimationHash != 0 && animator.HasState(0, state.AnimationHash);
                if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor) ||
                    !ReferenceEquals(actor.components?.animator, wrapper) ||
                    !ReferenceEquals(GetAnimator(actor), animator))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                if (hasState)
                {
                    if (remote.ControlledAnimator != animator)
                    {
                        RestoreAnimator(remote);
                        if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                            return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                        remote.ControlledAnimator = animator;
                        remote.OriginalAnimatorSpeed = animator.speed;
                        // This ghost uses owner poses rather than local input triggers.
                        animator.ResetTrigger("start_fishing");
                        if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                            return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                        animator.ResetTrigger("on_fishing_throw");
                        if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                            return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                    }

                    // Pause autonomous state-machine time, then evaluate the owner's
                    // pose on EVERY render frame after generic player visual writes.
                    // Native Throwing/swing states can auto-exit even when marked
                    // looping, so prediction must not cross a cycle boundary.
                    animator.speed = 0f;
                    if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                        return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                    float time = FishingAnimationPlayback.ProjectNormalizedTime(
                        state.AnimationTime, state.AnimationLength, state.AnimationSpeed,
                        Time.realtimeSinceStartup - remote.ReceivedAt);
                    animator.Play(state.AnimationHash, 0, time);
                    if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                        return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                    animator.Update(0f);
                    if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                        return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                }
                else
                    RestoreAnimator(remote);
            }
            else
                RestoreAnimator(remote);

            if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
            string fishIcon = state.Success && !string.IsNullOrEmpty(state.FishItemId)
                ? state.FishItemId : string.Empty;
            if (newSample || remote.FishIcon != fishIcon)
            {
                ItemDefinition definition = string.IsNullOrEmpty(fishIcon) ? null :
                    GameBalance.me?.GetDataOrNull<ItemDefinition>(fishIcon);
                if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                Sprite fishSprite = definition == null ? null :
                    EasySpritesCollection.GetSprite(new Item(fishIcon, 1).GetIcon(), false, string.Empty);
                if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                if (remote.FishRenderer != null)
                {
                    remote.FishRenderer.sprite = fishSprite;
                    if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                        return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                }
                Sprite shadowSprite = definition == null ? null :
                    EasySpritesCollection.GetSprite("fish_shadow", false, string.Empty);
                if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                if (remote.FishShadowRenderer != null)
                {
                    remote.FishShadowRenderer.sprite = shadowSprite;
                    if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                        return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                }
                remote.FishIcon = fishIcon;
            }
            if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
            remote.AppliedSequence = state.Sequence;
            remote.HasApplied = true;

            if (state.Phase == (byte)FishingGUI.FishingState.Pulling)
            {
                // Only continuous UI values are delayed; entering/exiting fishing
                // and catch outcomes always follow the newest authoritative phase.
                if (!remote.Ui.TrySample(Time.realtimeSinceStartup, out FishingUiFrame frame))
                    frame = GetUiFrame(state);
                if (!IsCurrentRenderTarget(session, sender, remote, state, player, actor))
                    return AbortRemoteRender(sender.m_SteamID, remote, state, renderGeneration, view);
                view.Render(actor, frame.RodPosition, frame.FishPosition,
                    frame.RodSize, frame.Progress, state.FacingRight);
            }
            else
                view.Hide();
            if (remote.RenderGeneration != renderGeneration)
                return IsCurrentRemoteIdentity(sender.m_SteamID, remote, state);
            return IsCurrentRenderTarget(session, sender, remote, state, player, actor) &&
                ReferenceEquals(remote.View, view);
        }

        private bool AbortRemoteRender(ulong peerId, RemoteFishing remote,
            FishingPresentationState state, uint renderGeneration, FishingSpectatorView view)
        {
            if (remote == null || remote.RenderGeneration != renderGeneration ||
                !ReferenceEquals(remote.View, view) || !IsCurrentRemoteIdentity(peerId, remote, state))
                return false;
            view.Hide();
            RestoreAnimator(remote);
            return false;
        }

        private void RemoveRemote(ulong id, string reason = "session reset", RemoteFishing expected = null,
            RemoteCleanup? capturedCleanup = null)
        {
            if (!remotes.TryGetValue(id, out RemoteFishing remote) ||
                (expected != null && !ReferenceEquals(remote, expected))) return;
            RemoteCleanup cleanup = capturedCleanup ?? CaptureRemoteCleanup(id, remote);
            if (!ReferenceEquals(cleanup.Remote, remote) || !ReferenceEquals(cleanup.State, remote.State) ||
                cleanup.RenderGeneration != remote.RenderGeneration)
                return;
            remotes.Remove(id);
            if (ReferenceEquals(remote.ControlledAnimator, cleanup.ControlledAnimator))
                remote.ControlledAnimator = null;
            try
            {
                if (cleanup.ControlledAnimator != null)
                    cleanup.ControlledAnimator.speed = cleanup.OriginalAnimatorSpeed;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Could not restore remote animator for {id}: {ex.Message}");
            }

            RestoreRemoteActorVisuals(cleanup);
            BaseCharacterComponent character = cleanup.Actor?.components?.character;
            if (character?.anim_state == CharAnimState.Fishing)
            {
                try
                {
                    if (!TryClearCapturedRemoteWorkAnimation(id, cleanup) &&
                        CanResetCapturedRemoteAnimation(id, cleanup, character))
                        character.SetAnimationState(CharAnimState.Idle, ItemDefinition.ItemType.None);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} Could not clear remote animation for {id}: {ex.Message}");
                }
            }

            try
            {
                cleanup.View?.Dispose();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Could not dispose remote view for {id}: {ex.Message}");
            }
            CoopMod.Logger.LogInfo($"{LogPrefix} Remote {id} stopped ({reason})");
        }

        private void RestoreRemoteActorVisuals(RemoteCleanup cleanup)
        {
            if (cleanup.Actor != null &&
                !HasSuccessorRemoteOwner(cleanup.PeerId, cleanup, cleanup.Actor))
            {
                try
                {
                    Vector3 scale = cleanup.Actor.transform.localScale;
                    scale.x = cleanup.OriginalScaleX;
                    cleanup.Actor.transform.localScale = scale;
                }
                catch { }
            }
            if (cleanup.FishRenderer != null &&
                !HasSuccessorRemoteOwner(cleanup.PeerId, cleanup, cleanup.FishRenderer))
            {
                try { cleanup.FishRenderer.sprite = null; }
                catch { }
            }
            if (cleanup.FishShadowRenderer != null &&
                !HasSuccessorRemoteOwner(cleanup.PeerId, cleanup, cleanup.FishShadowRenderer))
            {
                try { cleanup.FishShadowRenderer.sprite = null; }
                catch { }
            }
        }

        private bool CanResetCapturedRemoteAnimation(ulong id, RemoteCleanup cleanup,
            BaseCharacterComponent character)
        {
            if (cleanup.Online == null || cleanup.Player == null || cleanup.Actor == null || character == null ||
                !ReferenceEquals(cleanup.Session?.Online, cleanup.Online) ||
                !ReferenceEquals(cleanup.Player.wgo, cleanup.Actor) ||
                !ReferenceEquals(cleanup.Actor.components?.character, character) ||
                !IsCurrentCapturedSession(cleanup.Session) ||
                HasSuccessorRemoteOwner(id, cleanup, cleanup.Actor))
                return false;

            PlayerComponent mapped = cleanup.Online.GetRemotePlayerComponent(new CSteamID(id));
            return ReferenceEquals(mapped, cleanup.Player) &&
                ReferenceEquals(cleanup.Player.wgo, cleanup.Actor) &&
                ReferenceEquals(cleanup.Actor.components?.character, character) &&
                IsCurrentCapturedSession(cleanup.Session) &&
                !HasSuccessorRemoteOwner(id, cleanup, cleanup.Actor);
        }

        private bool HasSuccessorRemoteOwner(ulong peerId, RemoteCleanup cleanup, object resource)
        {
            foreach (var pair in remotes)
            {
                RemoteFishing candidate = pair.Value;
                if (candidate == null) continue;
                bool isCapturedVersion = ReferenceEquals(candidate, cleanup.Remote) &&
                    ReferenceEquals(candidate.State, cleanup.State) &&
                    candidate.RenderGeneration == cleanup.RenderGeneration;
                if (isCapturedVersion) continue;
                if (pair.Key == peerId ||
                    (resource is WorldGameObject actor && ReferenceEquals(candidate.Actor, actor)) ||
                    (resource is SpriteRenderer renderer &&
                        (ReferenceEquals(candidate.FishRenderer, renderer) ||
                         ReferenceEquals(candidate.FishShadowRenderer, renderer))) ||
                    (resource is BaseCharacterComponent character &&
                        ReferenceEquals(candidate.Actor?.components?.character, character)))
                    return true;
            }
            return false;
        }

        private static bool IsCurrentCapturedSession(SessionTarget session)
        {
            return session != null && MainGame.game_started &&
                ReferenceEquals(SteamP2PManager.Instance, session.Manager) &&
                ReferenceEquals(SteamLobbyManager.Instance, session.Lobby) &&
                ReferenceEquals(OnlineCoopManager.Instance, session.Online) &&
                session.Lobby.IsInLobby && session.Lobby.CurrentLobbyID == session.LobbyId &&
                session.Online.IsOnlineCoopEnabled &&
                session.Manager.IsStateReceiverSessionBound(session.Binding);
        }

        private bool TryClearCapturedRemoteWorkAnimation(ulong id, RemoteCleanup cleanup)
        {
            if (cleanup.Online == null || cleanup.Player == null || cleanup.Actor == null ||
                !ReferenceEquals(cleanup.Session?.Online, cleanup.Online) ||
                !ReferenceEquals(cleanup.Player.wgo, cleanup.Actor) ||
                !IsCurrentCapturedSession(cleanup.Session) ||
                HasSuccessorRemoteOwner(id, cleanup, cleanup.Actor))
                return false;
            PlayerComponent mapped = cleanup.Online.GetRemotePlayerComponent(new CSteamID(id));
            return ReferenceEquals(mapped, cleanup.Player) &&
                ReferenceEquals(cleanup.Player.wgo, cleanup.Actor) &&
                ReferenceEquals(cleanup.Remote?.Actor, cleanup.Actor) &&
                ReferenceEquals(cleanup.Remote?.Session, cleanup.Session) &&
                IsCurrentCapturedSession(cleanup.Session) &&
                !HasSuccessorRemoteOwner(id, cleanup, cleanup.Actor) &&
                ClearRemoteWorkAnimation(cleanup.Online, id);
        }

        private static bool ClearRemoteWorkAnimation(OnlineCoopManager online, ulong id)
        {
            online.ClearRemoteWorkAnimation(new CSteamID(id));
            return true;
        }

        private static void RestoreAnimator(RemoteFishing remote)
        {
            if (remote.ControlledAnimator != null)
                remote.ControlledAnimator.speed = remote.OriginalAnimatorSpeed;
            remote.ControlledAnimator = null;
        }

        private void ClearRemotes()
        {
            if (isClearingRemotes)
            {
                clearRemotesRequested = true;
                return;
            }
            isClearingRemotes = true;
            try
            {
                do
                {
                    clearRemotesRequested = false;
                    cleanupSnapshot.Clear();
                    foreach (var pair in remotes)
                        cleanupSnapshot.Add(CaptureRemoteCleanup(pair.Key, pair.Value));
                    for (int i = 0; i < cleanupSnapshot.Count; i++)
                    {
                        RemoteCleanup snapshot = cleanupSnapshot[i];
                        if (!IsCurrentRemoteIdentity(snapshot.PeerId, snapshot.Remote, snapshot.State))
                            continue;
                        try
                        {
                            RemoveRemote(snapshot.PeerId, "session reset", snapshot.Remote, snapshot);
                        }
                        catch (Exception ex)
                        {
                            CoopMod.Logger.LogWarning($"{LogPrefix} Cleanup failed for remote {snapshot.PeerId}: {ex.Message}");
                        }
                    }
                    cleanupSnapshot.Clear();
                }
                while (clearRemotesRequested);
            }
            finally
            {
                cleanupSnapshot.Clear();
                isClearingRemotes = false;
            }
        }
    }
}
