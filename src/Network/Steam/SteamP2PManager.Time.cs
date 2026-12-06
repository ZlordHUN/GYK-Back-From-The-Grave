using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        // One bounded current-session slot outlives the transport component.
        // Recreating that component is not permission to reuse wire sequences.
        private static ActorOperationSessionBinding retainedTimeSequenceSession;
        private static ulong retainedTimeSequenceGeneration;
        private static TimeSyncSequenceState retainedTimeSequences;
        private TimeSyncSequenceState timeSequences;
        private readonly ConditionalWeakTable<TimeSyncMessage, TimeContext> timePublications =
            new ConditionalWeakTable<TimeSyncMessage, TimeContext>();
        private object timeReceiveCycle = new object();
        private TimeAdmission pendingTimeSync, latestTimeSync, latestWakeTime;
        private bool hasPendingTimeSync, authorizingTimeSync, flushingTimeSync, sendingTimeSync;
        private static readonly FieldInfo TimeSingletonField = typeof(TimeOfDay).GetField(
            "_me", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo TimeSingletonReadyField = typeof(TimeOfDay).GetField(
            "_me_is_set", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        private sealed class TimeAdmission
        {
            internal CSteamID Sender;
            internal TimeSyncMessage Sample;
            internal TimeContext Context;
            internal float QueuedAt;
        }

        private sealed class TimeContext
        {
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal OnlineCoopManager Online;
            internal ActorOperationSessionBinding Session;
            internal ulong WorldGenerationId;
            internal TimeSyncSequenceState Sequences;
            internal object Cycle;
            internal MainGame Game;
            internal GameSave Save;
            internal WorldGameObject Player;
            internal Item PlayerData;
            internal object Root, Map, Objects;
            internal TimeOfDay Clock;

            private static bool Alive(object value) => !ReferenceEquals(value, null) &&
                (!(value is UnityEngine.Object native) || native != null);

            // A previously resolved singleton is proved through its native cache,
            // never a lazy lookup during the closing application proof.
            internal bool IsCurrent()
            {
                try
                {
                    bool current = SteamManager.Initialized && MainGame.game_started && Transport != null &&
                        ReferenceEquals(Instance, Transport) && ReferenceEquals(Transport.timeReceiveCycle, Cycle) &&
                        Lobby != null && ReferenceEquals(SteamLobbyManager.Instance, Lobby) && Lobby.IsInLobby &&
                        Session != null && Lobby.CurrentLobbyID.m_SteamID == Session.LobbyId &&
                        WorldGenerationId != 0UL &&
                        Transport.IsActiveWorldGenerationCurrent(Session, WorldGenerationId) &&
                        Online != null && ReferenceEquals(OnlineCoopManager.Instance, Online) && Online.IsOnlineCoopEnabled &&
                        Online.IsHost == (Session.Role == ActorOperationSessionRole.Host) &&
                        Transport.IsStateReceiverSessionBound(Session) &&
                        (Sequences == null || ReferenceEquals(Transport.timeSequences, Sequences)) &&
                        Alive(Game) && Save != null && Alive(Player) && PlayerData != null && Alive(Root) &&
                        Map != null && Objects != null && Alive(Clock) &&
                        ReferenceEquals(MainGame.me, Game) && ReferenceEquals(Game.save, Save) &&
                        ReferenceEquals(Game.player, Player) && ReferenceEquals(Player.data, PlayerData) &&
                        ReferenceEquals(Game.world_root, Root) && ReferenceEquals(Save.map, Map) &&
                        ReferenceEquals(WorldMap.objs, Objects) && TimeSingletonField != null &&
                        TimeSingletonField.FieldType == typeof(TimeOfDay) && TimeSingletonReadyField != null &&
                        TimeSingletonReadyField.FieldType == typeof(bool) &&
                        (bool)TimeSingletonReadyField.GetValue(null) && ReferenceEquals(TimeSingletonField.GetValue(null), Clock) &&
                        ReferenceEquals(Instance, Transport) && ReferenceEquals(Transport.timeReceiveCycle, Cycle) &&
                        Transport.IsStateReceiverSessionBound(Session) &&
                        Transport.IsActiveWorldGenerationCurrent(Session, WorldGenerationId);
                    // This passive verdict is deliberately last: a failed schema
                    // report callback cannot be followed by sequence/queue writes.
                    bool covered = TimeSyncMessage.EnsureRecordTypeCoverage();
                    return current && covered;
                }
                catch (Exception) { return false; }
            }
        }

        private TimeContext CaptureTimeContext()
        {
            var context = new TimeContext { Transport = this, Cycle = timeReceiveCycle,
                Lobby = SteamLobbyManager.Instance, Online = OnlineCoopManager.Instance,
                Game = MainGame.me };
            context.Save = context.Game?.save;
            context.Player = context.Game?.player;
            context.PlayerData = context.Player?.data;
            context.Root = context.Game?.world_root;
            context.Map = context.Save?.map;
            context.Objects = WorldMap.objs;
            ulong lobby = context.Lobby?.CurrentLobbyID.m_SteamID ?? 0;
            ActorOperationSession.TryGetLobbyBinding(lobby, out context.Session);
            context.WorldGenerationId = context.Session == null ? 0UL : ActiveWorldGenerationId;
            // Resolve only after the other native owners and session are pinned.
            context.Clock = TimeOfDay.me;
            return context;
        }

        private static bool SameTimeSession(ActorOperationSessionBinding left, ActorOperationSessionBinding right) =>
            left != null && right != null && left.LobbyId == right.LobbyId &&
            left.HostSteamId == right.HostSteamId && left.LocalActorSteamId == right.LocalActorSteamId &&
            left.Epoch == right.Epoch && left.Role == right.Role;

        private bool BindTimeSequenceState(TimeContext context)
        {
            if (!context.IsCurrent()) return false;
            if (retainedTimeSequences == null || !SameTimeSession(retainedTimeSequenceSession, context.Session) ||
                retainedTimeSequenceGeneration != context.WorldGenerationId)
            {
                retainedTimeSequenceSession = context.Session;
                retainedTimeSequenceGeneration = context.WorldGenerationId;
                retainedTimeSequences = new TimeSyncSequenceState();
            }
            if (!ReferenceEquals(timeSequences, retainedTimeSequences))
            {
                timeSequences = retainedTimeSequences;
                pendingTimeSync = latestTimeSync = latestWakeTime = null;
                hasPendingTimeSync = false;
            }
            context.Sequences = timeSequences;
            return context.IsCurrent();
        }

        private static bool TimeMessageMatches(TimeSyncMessage sample, ActorOperationSessionBinding session) =>
            sample != null && session != null && sample.LobbyId == session.LobbyId &&
            sample.HostSteamId == session.HostSteamId && sample.SessionEpoch == session.Epoch;

        // Complete bounded membership selection, then close every native query
        // with the original context. No caller callback belongs in publication.
        private bool AuthenticateTimeContext(TimeContext context, bool host, out List<CSteamID> recipients)
        {
            recipients = null;
            if (!context.IsCurrent() || context.Session.Role != (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) ||
                !TryGetStateReceiverSession(out var current) || !ReferenceEquals(current, context.Session)) return false;
            CSteamID actor = SteamUser.GetSteamID();
            CSteamID owner = SteamMatchmaking.GetLobbyOwner(new CSteamID(context.Session.LobbyId));
            if (actor.m_SteamID != context.Session.LocalActorSteamId || owner.m_SteamID != context.Session.HostSteamId ||
                (host ? actor != owner : actor == owner)) return false;
            int count = context.Lobby.GetLobbyMemberCount();
            if (count < (host ? 1 : 2) || count > 4) return false;
            var seen = new HashSet<ulong>();
            var selected = new List<CSteamID>(count - 1);
            for (int i = 0; i < count; i++)
            {
                CSteamID peer = SteamMatchmaking.GetLobbyMemberByIndex(new CSteamID(context.Session.LobbyId), i);
                if (peer == CSteamID.Nil || !seen.Add(peer.m_SteamID)) return false;
                if (peer != actor && context.Lobby.IsPeerCompatibilityValidated(peer)) selected.Add(peer);
            }
            if (!seen.Contains(actor.m_SteamID) || !seen.Contains(owner.m_SteamID) ||
                (!host && !selected.Contains(owner))) return false;
            var confirmed = new HashSet<ulong>();
            for (int i = 0; i < count; i++)
            {
                CSteamID peer = SteamMatchmaking.GetLobbyMemberByIndex(new CSteamID(context.Session.LobbyId), i);
                if (peer == CSteamID.Nil || !seen.Contains(peer.m_SteamID) || !confirmed.Add(peer.m_SteamID)) return false;
            }
            if (confirmed.Count != count || context.Lobby.GetLobbyMemberCount() != count ||
                SteamUser.GetSteamID() != actor || SteamMatchmaking.GetLobbyOwner(new CSteamID(context.Session.LobbyId)) != owner ||
                !context.IsCurrent()) return false;
            foreach (CSteamID peer in selected) if (!context.Lobby.HasCachedPeerCompatibility(peer.m_SteamID)) return false;
            selected.Sort((a, b) => a.m_SteamID.CompareTo(b.m_SteamID));
            recipients = selected;
            return true;
        }

        // True certifies one frozen sample and an attempted bounded unreliable
        // publication, not delivery or native application. A refused datagram
        // need not prevent the reliable WakeAll carrying this SAME sample.
        internal bool TryBroadcastTimeSync(int day, float timeK, Func<bool> isStillCurrent, out TimeSyncMessage message)
        {
            message = null;
            if (!TimeSyncMessage.EnsureRecordTypeCoverage() || sendingTimeSync || isStillCurrent == null) return false;
            sendingTimeSync = true;
            try
            {
                var context = CaptureTimeContext();
                if (!AuthenticateTimeContext(context, true, out var recipients) || !BindTimeSequenceState(context) ||
                    !isStillCurrent() || !context.IsCurrent() ||
                    !TimeSyncMessage.TryCreate(context.Session.LobbyId, context.Session.HostSteamId, context.Session.Epoch,
                        context.Sequences.NextSend, day, timeK, out _) ||
                    !context.Sequences.TryReserveSend(out uint sequence) ||
                    !TimeSyncMessage.TryCreate(context.Session.LobbyId, context.Session.HostSteamId, context.Session.Epoch,
                        sequence, day, timeK, out var sample)) return false;
                byte[] frame = TimeSyncCodec.Write(sample);
                if (frame == null || !context.IsCurrent() || !isStillCurrent()) return false;
                foreach (CSteamID peer in recipients)
                {
                    if (!IsCurrentLobbyMember(peer) || !context.Lobby.IsPeerCompatibilityValidated(peer) ||
                        !context.IsCurrent() || !isStillCurrent() || !context.IsCurrent() ||
                        !context.Lobby.HasCachedPeerCompatibility(peer.m_SteamID)) return false;
                    // All live admission queries precede the caller's final
                    // native proof. The bounded packet never enters RNET queues.
                    SendBinaryImmediate(peer, (byte[])frame.Clone(), EP2PSend.k_EP2PSendUnreliable, 0);
                    if (!context.IsCurrent() || !isStillCurrent() || !context.IsCurrent()) return false;
                }
                if (!context.IsCurrent() || !isStillCurrent() || !context.IsCurrent()) return false;
                timePublications.Add(sample, context);
                message = sample;
                return true;
            }
            catch (Exception) { return false; }
            finally { sendingTimeSync = false; }
        }

        internal bool IsTimeSyncPublicationCurrent(TimeSyncMessage sample) => sample != null &&
            timePublications.TryGetValue(sample, out var context) && context.IsCurrent() &&
            TimeMessageMatches(sample, context.Session) && TimeSyncMessage.EnsureRecordTypeCoverage();

        private void HandleTimeSyncMessage(CSteamID sender, ref MsgReader reader)
        {
            if (!TimeSyncMessage.EnsureRecordTypeCoverage() || authorizingTimeSync ||
                reader.Op != Op.TimeSync || !TimeSyncCodec.TryRead(ref reader, out var sample)) return;
            authorizingTimeSync = true;
            try
            {
                var context = CaptureTimeContext();
                if (!TimeMessageMatches(sample, context.Session) || sender.m_SteamID != sample.HostSteamId ||
                    !AuthenticateTimeContext(context, false, out _) || !BindTimeSequenceState(context) ||
                    !context.Lobby.HasCachedPeerCompatibility(sender.m_SteamID) || !context.IsCurrent()) return;
                if (!context.Sequences.TryAcceptSample(sample.Sequence)) { timeSyncsCoalesced++; return; }
                if (hasPendingTimeSync) timeSyncsCoalesced++;
                var admission = new TimeAdmission { Sender = sender, Sample = sample, Context = context,
                    QueuedAt = Time.realtimeSinceStartup };
                // Accept the monotonic floor BEFORE any subscriber/logger can
                // reenter. Flush never assigns a detached older floor afterward.
                latestTimeSync = pendingTimeSync = admission;
                hasPendingTimeSync = true;
                timeSyncsQueued++;
            }
            catch (Exception) { }
            finally { authorizingTimeSync = false; }
        }

        internal bool IsTimeSyncMessageCurrent(CSteamID sender, TimeSyncMessage sample)
        {
            var admission = latestTimeSync;
            return admission != null && admission.Sender == sender && ReferenceEquals(admission.Sample, sample) &&
                admission.Context.IsCurrent() && admission.Context.Lobby.HasCachedPeerCompatibility(sender.m_SteamID) &&
                admission.Context.Sequences.IsLatestSample(sample.Sequence) && ReferenceEquals(latestTimeSync, admission) &&
                admission.Context.IsCurrent();
        }

        private void FlushPendingTimeSync()
        {
            // A schema refusal at the pump boundary must not consume the
            // retained candidate. Once dispatch starts, callbacks may revoke
            // the lease and the original admission is intentionally consumed.
            if (!TimeSyncMessage.EnsureRecordTypeCoverage() || flushingTimeSync || !hasPendingTimeSync) return;
            flushingTimeSync = true;
            var admission = pendingTimeSync;
            pendingTimeSync = null;
            hasPendingTimeSync = false;
            try
            {
                if (admission == null || !IsTimeSyncMessageCurrent(admission.Sender, admission.Sample)) return;
                float age = Mathf.Max(0f, (Time.realtimeSinceStartup - admission.QueuedAt) * 1000f);
                if (age > maxTimeSyncManagedAgeMilliseconds) maxTimeSyncManagedAgeMilliseconds = age;
                var handlers = OnTimeSyncReceived;
                if (handlers == null) return;
                foreach (Action<CSteamID, TimeSyncMessage> handler in handlers.GetInvocationList())
                {
                    // Cached identity protects deferred application; dispatch
                    // additionally refreshes live Steam authority for every
                    // subscriber, then closes against the ORIGINAL admission.
                    if (!AuthenticateTimeContext(admission.Context, false, out _) ||
                        !IsTimeSyncMessageCurrent(admission.Sender, admission.Sample)) return;
                    try { handler(admission.Sender, admission.Sample); }
                    catch (Exception) { /* One subscriber cannot replay the clock or skip its freshness floor. */ }
                    if (!AuthenticateTimeContext(admission.Context, false, out _) ||
                        !IsTimeSyncMessageCurrent(admission.Sender, admission.Sample)) return;
                }
                // This is dispatch telemetry only; bounded native catch-up may
                // still be pending or may reject a stale application lifetime.
                timeSyncsApplied++;
            }
            catch (Exception) { /* A failed live admission query owns no dispatch. */ }
            finally { flushingTimeSync = false; }
        }

        internal bool TryAcceptWakeTime(CSteamID sender, TimeSyncMessage sample, out Func<bool> isStillCurrent)
        {
            isStillCurrent = null;
            if (!TimeSyncMessage.EnsureRecordTypeCoverage() || authorizingTimeSync || sample == null) return false;
            authorizingTimeSync = true;
            try
            {
                var context = CaptureTimeContext();
                if (!TimeMessageMatches(sample, context.Session) || sender.m_SteamID != sample.HostSteamId ||
                    !AuthenticateTimeContext(context, false, out _) || !BindTimeSequenceState(context) ||
                    !context.Lobby.HasCachedPeerCompatibility(sender.m_SteamID) || !context.IsCurrent() ||
                    !context.Sequences.TryAcceptWake(sample.Sequence)) return false;
                var admission = new TimeAdmission { Sender = sender, Sample = sample, Context = context };
                latestWakeTime = admission;
                if (hasPendingTimeSync && pendingTimeSync.Sample.Sequence <= sample.Sequence)
                { pendingTimeSync = null; hasPendingTimeSync = false; timeSyncsCoalesced++; }
                isStillCurrent = () => ReferenceEquals(latestWakeTime, admission) &&
                    context.Sequences.LastWakeSequence == sample.Sequence && context.IsCurrent() &&
                    context.Lobby.HasCachedPeerCompatibility(sender.m_SteamID) &&
                    ReferenceEquals(latestWakeTime, admission) && context.IsCurrent() &&
                    TimeSyncMessage.EnsureRecordTypeCoverage();
                return true;
            }
            catch (Exception) { return false; }
            finally { authorizingTimeSync = false; }
        }

        private void ClearTimeSyncReceiveState()
        {
            timeReceiveCycle = new object();
            pendingTimeSync = latestTimeSync = latestWakeTime = null;
            hasPendingTimeSync = false;
            // Keep counters/floors for this session tuple. Receiver churn,
            // transport housekeeping or same-session rebinding is not a new epoch.
        }

        private void RemoveTimeSyncPeer(CSteamID peer)
        {
            if (pendingTimeSync?.Sender == peer) { pendingTimeSync = null; hasPendingTimeSync = false; }
            if (latestTimeSync?.Sender == peer) latestTimeSync = null;
            if (latestWakeTime?.Sender == peer) latestWakeTime = null;
        }
    }
}
