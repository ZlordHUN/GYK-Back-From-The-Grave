using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Utils;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The record round of a roster of more than the host, bound to the running game (Phase A slice NP3).
    /// This file builds the multi-member adapters independently of the request switch, so a live
    /// session can enable the feature after its checkpoint binding was created. The setting controls
    /// new requests; an existing runtime still pumps, cancels and retires its round when disabled.
    /// The game-independent rules live in <c>MultiplayerSaveHostRuntime</c>, its transport and the
    /// round; this file only names the game reads they are given.
    /// </summary>
    internal static partial class HostCheckpointProduction
    {
        // The host's door for the lane's frames (MultiplayerSaveHostIngress, which has the rules and the
        // tests): the running session's runtime; a binding built for an admitted member's first save request,
        // because a client's request can arrive before the host has saved even once (a binding that cannot be
        // built, as when this game was not opened from a campaign checkpoint save, is not retried on every
        // frame); and a bounded log of what it drops, one line per sender and interval, not one a frame.
        private static readonly System.Diagnostics.Stopwatch ingressClock =
            System.Diagnostics.Stopwatch.StartNew();

        private static long IngressMilliseconds() => ingressClock.ElapsedMilliseconds;

        private static readonly MultiplayerSaveHostIngress ingress = new MultiplayerSaveHostIngress(
            IngressMilliseconds,
            new MultiplayerSaveRefusalLog(line => CoopMod.Logger.LogInfo(line), IngressMilliseconds),
            new MultiplayerSaveRefusalLog(line => CoopMod.Logger.LogWarning(line), IngressMilliseconds),
            SendIngressRefusal);

        // The refusal a dropped save request of an admitted member is answered with when no runtime can send it.
        private static bool SendIngressRefusal(ulong member, byte[] frame)
        {
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            return transport != null && transport.TrySendMultiplayerSave(member, frame,
                () => transport.WorldEntryAdmissionSession != null);
        }

        // ------------------------------------------------------------------------
        // Switch-on wiring of the binding

        private static HostCheckpointSessionCensus CreateCensus()
            => new HostCheckpointSessionCensus(ReadRosterFacts);

        private static IHostCheckpointMemberRecords CreateMemberRecords()
            => new HostCheckpointCompositeRecords(
                new HostCheckpointHostRecords(ProduceHostRecord),
                new TypedCapsuleCharacterAdmission());

        // The service always gets its round-capable record seam and runtime. The setting is checked at
        // each request boundary, so a binding created while it was off is ready if the host enables it.
        private static bool TryAttachRounds(Binding binding, HostCheckpointService service,
            out string refusal)
        {
            refusal = string.Empty;
            refusal = "the multiplayer save runtime could not be built";
            if (!MultiplayerSaveHostRuntime.TryCreate(service,
                    new LanePort(binding.Transport, binding.Session), new HostLocalWorldFreeze(),
                    new RoundIntervalGuard(binding), SaveCutItemHold.AskPreparation, null, null, null,
                    out MultiplayerSaveHostRuntime runtime))
                return false;
            // Another player's save is automatic: it goes to the Auto Save (user decisions 2026-12-04).
            runtime.RequestPolicy = GraveyardKeeperCoop.Patches.CoopAutoSaveRequestPolicy.Shared;
            binding.Runtime = runtime;
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// The census of a roster of more than the host: the same passive in-memory facts as the count
        /// reader, naming the remote players whose lobby admission completed. No Steam or native query,
        /// no lease and no store read, because it runs inside the stopped-save cut's fence.
        /// </summary>
        private static bool ReadRosterFacts(out ulong lobbyId, out ulong sessionEpoch,
            out ulong hostSteamId, out ulong localActorSteamId, out bool localIsHost,
            out IReadOnlyList<ulong> admittedRemoteActors)
        {
            lobbyId = 0UL;
            sessionEpoch = 0UL;
            hostSteamId = 0UL;
            localActorSteamId = 0UL;
            localIsHost = false;
            admittedRemoteActors = new ulong[0];

            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            SteamLobbyManager lobby = SteamLobbyManager.ExistingInstance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            if (transport == null || lobby == null || online == null || session == null ||
                !MainGame.game_started || !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId)
                return false;
            if (!ActorOperationSession.TryGetCurrent(session.LobbyId, session.LocalActorSteamId,
                    session.HostSteamId, out ActorOperationSessionBinding live, out _) ||
                !ReferenceEquals(live, session))
                return false;

            lobbyId = session.LobbyId;
            sessionEpoch = session.Epoch;
            hostSteamId = session.HostSteamId;
            localActorSteamId = session.LocalActorSteamId;
            localIsHost = session.Role == ActorOperationSessionRole.Host && lobby.IsHost &&
                online.IsHost;
            admittedRemoteActors = transport.CopyCompletedLobbyPeerAdmissions();
            return true;
        }

        // ------------------------------------------------------------------------
        // The host's own save, as a round

        /// <summary>
        /// Begins the host's own save of the running game as a round. Main thread only. True means the
        /// round is open and <paramref name="completed"/> will be called once, from a later frame;
        /// false means the save was answered at once.
        /// </summary>
        internal static bool TryBeginRoundSave(MainGame game, GameSave save, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session, Action<TypedHostSaveAnswer> completed,
            out TypedHostSaveAnswer immediate)
            => TryBeginRoundSave(game, save, sessionSlot, session, Guid.Empty, completed,
                out immediate);

        /// <summary>
        /// As above; a non-empty <paramref name="newCampaignId"/> saves the running game as that
        /// separate new campaign (a named save that keeps every other save).
        /// </summary>
        internal static bool TryBeginRoundSave(MainGame game, GameSave save, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session, Guid newCampaignId,
            Action<TypedHostSaveAnswer> completed, out TypedHostSaveAnswer immediate)
        {
            immediate = null;
            try
            {
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                if (!MainGame.game_started || game == null || save == null || sessionSlot == null ||
                    session == null || transport == null || !ReferenceEquals(MainGame.me, game) ||
                    !ReferenceEquals(game.save, save) || !ReferenceEquals(game.save_slot, sessionSlot) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, session))
                {
                    immediate = TypedHostSaveAnswer.NotSaved("the session changed");
                    return false;
                }
                if (!TryGetBinding(out Binding binding, out string refusal))
                {
                    immediate = TypedHostSaveAnswer.NotSaved(refusal);
                    return false;
                }
                if (binding.Runtime == null)
                {
                    immediate = TypedHostSaveAnswer.NotSaved(
                        "saving with other players is not available yet");
                    return false;
                }
                return binding.Runtime.TryBeginHostSave(newCampaignId, completed, out immediate);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[HostCheckpoint] The host's round save failed: " + ex);
                immediate = TypedHostSaveAnswer.CommitUncertain("it failed unexpectedly (" +
                    ex.GetType().Name + ")", "something unexpected happened inside the game (see the log)");
                return false;
            }
        }

        // ------------------------------------------------------------------------
        // The lane: frames in, one pump a frame, the session's end

        /// <summary>
        /// One frame of the multiplayer save lane for a host. An upload is for an open round, so it
        /// never builds a binding; an admitted member's first save request may, once in a while.
        /// </summary>
        internal static void ReceiveMultiplayerSave(SteamP2PManager transport, ulong sender,
            byte[] data, int length, MultiplayerSaveReceiveContext context)
            => ingress.Receive(sender, data, length, context, () => RuntimeFor(transport),
                TryBuildRuntime);

        /// <summary>Ends an already-open round through the ordinary runtime path when the setting turns off.</summary>
        internal static void CancelMultiplayerSaveIfDisabled(SteamP2PManager transport)
            => RuntimeFor(transport)?.OnSettingDisabled();

        // The runtime of a binding built now; false with the reason when this game has none.
        private static bool TryBuildRuntime(out MultiplayerSaveHostRuntime runtime, out string refusal)
        {
            runtime = null;
            if (!TryGetBinding(out Binding binding, out refusal)) return false;
            runtime = binding.Runtime;
            if (runtime != null) return true;
            refusal = "the binding has no multiplayer save runtime";
            return false;
        }

        /// <summary>One frame of the open round: the deadline, the census, the head and the end.</summary>
        internal static void PumpMultiplayerSave(SteamP2PManager transport)
            => RuntimeFor(transport)?.Pump();

        internal static void NotifyMultiplayerSavePeerLeft(SteamP2PManager transport, ulong peer)
            => RuntimeFor(transport)?.OnPeerLeft(peer);

        internal static void NotifyMultiplayerSaveRosterChanged(SteamP2PManager transport)
            => RuntimeFor(transport)?.OnRosterChanged();

        /// <summary>
        /// The session ended or was replaced: an open round is cancelled (the host thawed, the other
        /// players told, the holds released) before the binding goes.
        /// </summary>
        internal static void RetireMultiplayerSave(SteamP2PManager transport)
        {
            Binding old = current;
            if (old == null || old.Runtime == null || !ReferenceEquals(old.Transport, transport))
                return;
            current = null;
            old.Runtime.Retire();
        }

        // The runtime of the one running session, only while it is still the transport's own session.
        private static MultiplayerSaveHostRuntime RuntimeFor(SteamP2PManager transport)
        {
            Binding binding = current;
            if (binding == null || binding.Runtime == null || binding.Runtime.IsRetired ||
                transport == null || !ReferenceEquals(binding.Transport, transport) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, binding.Session))
                return null;
            return binding.Runtime;
        }

        // ------------------------------------------------------------------------
        // What the runtime is given

        /// <summary>
        /// A fresh freeze of this peer's own game for one round (the same pause and saving icon the host's
        /// round uses), for a member that was asked for its character. It thaws only what it froze.
        /// </summary>
        internal static IHostLocalFreeze NewLocalWorldFreeze() => new HostLocalWorldFreeze();

        /// <summary>The host runtime's reads of the game: the session, the stream, the names and the chat.</summary>
        private sealed class LanePort : IMultiplayerSaveHostPort
        {
            private readonly SteamP2PManager transport;
            private readonly ActorOperationSessionBinding session;

            internal LanePort(SteamP2PManager manager, ActorOperationSessionBinding binding)
            {
                transport = manager;
                session = binding;
            }

            public bool TryReadSession(out MultiplayerSaveSession laneSession)
                => transport.TryReadHostedMultiplayerSaveSession(session, out laneSession);

            public bool TrySend(ulong member, byte[] frame, Func<bool> stillCurrent)
                => transport.TrySendMultiplayerSave(member, frame, stillCurrent);

            // The lobby's name for the player; Steam answers "[unknown]" for one it does not know.
            public string NameOf(ulong steamId)
            {
                try
                {
                    return SteamManager.Initialized
                        ? SteamFriends.GetFriendPersonaName(new CSteamID(steamId))
                        : null;
                }
                catch (Exception) { return null; }
            }

            public void Chat(string line)
            {
                try { ChatManager.AddMessage("[System] " + line); }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[MultiplayerSave] Chat line: " + ex.Message);
                }
            }

            // The lobby's own chat lane carries the line to each player as a system line (no bubble
            // over the host); no frame of the save lane carries a name.
            public void ChatToMembers(IReadOnlyList<ulong> members, string line)
            {
                try { LobbyChatSync.SendSystemLineTo(members, line); }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[MultiplayerSave] Chat to members: " + ex.Message);
                }
            }

            public void Log(string line) => CoopMod.Logger.LogInfo(line);
        }

        /// <summary>
        /// The host's own game while a round runs: the world stops (the vanilla pause, which stops game
        /// time and every component's update, and with it the keeper's input) and the saving icon shows
        /// for everyone (the manual save ledger, mirrored to every lobby member). It changes only what
        /// it finds on: a game that was already paused, by the menu the save was asked from or by a
        /// window, is left paused when the round ends. Released once, whatever the round's end.
        /// </summary>
        private sealed class HostLocalWorldFreeze : IHostLocalFreeze
        {
            private ManualSaveIndicatorSync.LocalSaveLease icon;
            private HostWorldPauseFreezeController pause;
            private bool entered;
            private MainGame game;
            private GameSave save;
            private SaveSlotData slot;
            private SteamP2PManager transport;
            private SteamLobbyManager lobby;
            private ActorOperationSessionBinding session;
            private ulong actorSteamId;
            private ulong worldGenerationId;
            private ZombieWorkerBook.CheckpointLease workerCheckpoint;

            public bool TryEnter(out string refusal)
            {
                refusal = "the host's world is not ready to be held";
                if (entered || workerCheckpoint != null || !TryCaptureWorld(out refusal))
                    return false;
                try
                {
                    // A host's checkpoint shares its worker book; a member's local upload freeze
                    // belongs to the member and must not consult the host-only authority book.
                    if (session.Role == ActorOperationSessionRole.Host &&
                        !TryBeginWorkerCheckpoint(session, out workerCheckpoint, out refusal))
                        return false;
                    pause = new HostWorldPauseFreezeController(() => MainGame.paused,
                        MainGame.SetPausedMode, IsCapturedWorldCurrent);
                    if (!pause.TryEnter(out refusal))
                    {
                        pause = null;
                        Release();
                        return false;
                    }
                    entered = true;
                    icon = ManualSaveIndicatorSync.BeginTrackedLocal();
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[MultiplayerSave] The host could not be frozen: " + ex);
                    Release();
                    return false;
                }
                refusal = string.Empty;
                return true;
            }

            public void Release()
            {
                if (!entered && pause == null && icon == null && workerCheckpoint == null) return;
                entered = false;
                try
                {
                    if (pause != null) pause.Release();
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[MultiplayerSave] The host could not be thawed: " + ex);
                }
                finally
                {
                    pause = null;
                    try
                    {
                        if (icon != null) ManualSaveIndicatorSync.EndTrackedLocal(icon);
                    }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogWarning("[MultiplayerSave] The saving icon stayed on: " + ex.Message);
                    }
                    icon = null;
                    workerCheckpoint?.Dispose();
                    workerCheckpoint = null;
                }
            }

            private bool TryCaptureWorld(out string refusal)
            {
                refusal = "the host's world is not ready to be held";
                game = MainGame.me;
                save = game?.save;
                slot = game?.save_slot;
                transport = SteamP2PManager.ExistingInstance;
                lobby = SteamLobbyManager.ExistingInstance;
                session = transport?.WorldEntryAdmissionSession;
                actorSteamId = session?.LocalActorSteamId ?? 0UL;
                worldGenerationId = transport?.ActiveWorldGenerationId ?? 0UL;
                if (!MainGame.game_started || game == null || save == null || slot == null ||
                    game.player_char == null || transport == null || lobby == null || session == null ||
                    worldGenerationId == 0UL || !SteamManager.Initialized || !lobby.IsInLobby ||
                    lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                    !transport.IsCurrentWorldEntryAdmissionSession(session) ||
                    !ActorOperationSession.TryGetCurrent(session.LobbyId, session.LocalActorSteamId,
                        session.HostSteamId, out ActorOperationSessionBinding live, out _) ||
                    !ReferenceEquals(live, session))
                    return false;

                if (session.Role == ActorOperationSessionRole.Host)
                {
                    if (actorSteamId != session.HostSteamId || !lobby.IsHost ||
                        SteamUser.GetSteamID().m_SteamID != actorSteamId ||
                        SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID).m_SteamID !=
                            session.HostSteamId ||
                        !transport.TryReadHostedMultiplayerSaveSession(session,
                            out MultiplayerSaveSession hostSession) ||
                        !hostSession.Matches(session.LobbyId, session.HostSteamId, session.Epoch,
                            worldGenerationId))
                        return false;
                }
                else if (session.Role == ActorOperationSessionRole.Client)
                {
                    if (actorSteamId == 0UL || actorSteamId == session.HostSteamId || lobby.IsHost ||
                        !transport.TryReadMemberMultiplayerSaveSession(
                            out MultiplayerSaveSession memberSession, out ulong currentActor) ||
                        currentActor != actorSteamId ||
                        !memberSession.Matches(session.LobbyId, session.HostSteamId, session.Epoch,
                            worldGenerationId))
                        return false;
                }
                else return false;

                refusal = string.Empty;
                return true;
            }

            private bool IsCapturedWorldCurrent()
            {
                if (!MainGame.game_started || game == null || save == null || slot == null ||
                    transport == null || lobby == null || session == null ||
                    !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, save) ||
                    !ReferenceEquals(game.save_slot, slot) ||
                    !ReferenceEquals(SteamP2PManager.ExistingInstance, transport) ||
                    !ReferenceEquals(SteamLobbyManager.ExistingInstance, lobby) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                    transport.ActiveWorldGenerationId != worldGenerationId ||
                    !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                    !SteamManager.Initialized || !transport.IsCurrentWorldEntryAdmissionSession(session) ||
                    !ActorOperationSession.TryGetCurrent(session.LobbyId, session.LocalActorSteamId,
                        session.HostSteamId, out ActorOperationSessionBinding live, out _) ||
                    !ReferenceEquals(live, session) ||
                    SteamUser.GetSteamID().m_SteamID != actorSteamId)
                    return false;
                if (session.Role == ActorOperationSessionRole.Host)
                    return actorSteamId == session.HostSteamId && lobby.IsHost &&
                        SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID).m_SteamID ==
                            session.HostSteamId;
                return session.Role == ActorOperationSessionRole.Client &&
                    actorSteamId != session.HostSteamId && !lobby.IsHost &&
                    transport.TryReadMemberMultiplayerSaveSession(
                        out MultiplayerSaveSession memberSession, out ulong currentActor) &&
                    currentActor == actorSteamId && memberSession.Matches(session.LobbyId,
                        session.HostSteamId, session.Epoch, worldGenerationId);
            }
        }

        /// <summary>
        /// Looks at the campaign's actor-operation interval before a round freezes anyone: the writer
        /// is taken first and held until the round exits, then the store is read in three answers (an
        /// interval, none, or unreadable), so no interval is born between the look and the publish.
        /// </summary>
        private sealed class RoundIntervalGuard : IHostCheckpointIntervalGuard
        {
            private readonly Binding binding;

            internal RoundIntervalGuard(Binding owner)
            {
                binding = owner;
            }

            public bool TryHold(CampaignRevisionReference head, out IDisposable hold,
                out HostCheckpointIntervalEvidence evidence, out string refusal)
            {
                hold = null;
                evidence = HostCheckpointIntervalEvidence.Unreadable;
                refusal = "the interval store could not be read";
                if (head == null || head.CampaignId != binding.CampaignId) return false;
                ICheckpointPublicationFiles files = CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
                if (!ActiveCampaignSelectionStore.TryReadSelection(binding.CatalogRoot,
                        binding.CampaignId, files, out ActiveCampaignSelectionRecord selection, out _) ||
                    selection == null || selection.StoreId != binding.StoreId ||
                    selection.Generation != binding.SelectionGeneration)
                {
                    refusal = "the campaign is no longer selected at the slot's store and generation";
                    return false;
                }
                if (!ActorOperationIntervalStore.TryAcquireWriter(binding.CatalogRoot,
                        binding.CampaignId, binding.StoreId, files,
                        out ActorOperationIntervalStore.WriterSession writer,
                        out ActorOperationIntervalFailure failure) || writer == null)
                {
                    refusal = "the interval writer was unavailable (" + failure + ")";
                    return false;
                }
                switch (CampaignNewcomerEnrollmentPublication.ClassifyInterval(binding.CatalogRoot,
                    binding.StoreRoot, binding.CampaignId, selection.InitializationLifecycleId, files))
                {
                    case ActorOperationIntervalEvidence.Absent:
                        evidence = HostCheckpointIntervalEvidence.Absent;
                        break;
                    case ActorOperationIntervalEvidence.Present:
                        evidence = HostCheckpointIntervalEvidence.Present;
                        break;
                    default:
                        evidence = HostCheckpointIntervalEvidence.Unreadable;
                        break;
                }
                hold = writer;
                refusal = string.Empty;
                return true;
            }
        }
    }
}
