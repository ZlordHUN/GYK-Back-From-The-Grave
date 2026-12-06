using System;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The running game's end of the story-item record. On the host it binds the judge to the session and
    /// the campaign it runs, seeds the live record from the campaign's head (so what the story held and
    /// used up before this session is never lost), registers that record as the next checkpoint's
    /// story-item section, applies only host-owned producer/settlement evidence, acknowledges but does not
    /// apply unsupported member reports, and sends the whole record when it changes or a report is
    /// processed. On a member it keeps unanswered reports and repeats them, and installs the host's record.
    /// <para>
    /// A game that was not opened from a campaign checkpoint (a legacy save) has no campaign and no
    /// checkpoint to ride in: its record lives for the session. The 59-item policy is eligibility, not proof.
    /// Client acquisitions that have no host-owned settlement/native evidence, and remote consumptions
    /// without such evidence, remain unsupported. Every entry point is a no-op outside an online session.
    /// </para>
    /// </summary>
    internal static class StoryQuestItemRuntime
    {
        private const float TickSeconds = 1f;
        private const float RefreshSeconds = 30f;

        private sealed class HostBinding
        {
            internal SteamP2PManager Transport;
            internal ActorOperationSessionBinding Session;
            internal MainGame Game;
            internal GameSave Save;
            internal SaveSlotData Slot;
            internal Guid CampaignId;
            internal ulong WorldGenerationId;
        }

        private static HostBinding host;
        private static float nextTickAt;
        private static float nextRefreshAt;
        private static SteamP2PManager subscribedTransport;

        private static StoryQuestItemOutbox outbox;
        private static SteamP2PManager clientTransport;
        private static ActorOperationSessionBinding clientSession;
        private static Guid clientCampaign;
        private static readonly System.Collections.Generic.HashSet<string> noted =
            new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);

        internal static int PendingClientReportCount => outbox?.Count ?? 0;

        /// <summary>
        /// The quest session started or ended. A member forgets what it was about to tell the old host; the
        /// host keeps its live record, which is the campaign's and not the session's, and is rebound on the
        /// next tick. A different game or save is recognised there and re-seeded from its own head.
        /// </summary>
        internal static void ResetSession()
        {
            outbox = null;
            clientTransport = null;
            clientSession = null;
            clientCampaign = Guid.Empty;
            nextTickAt = 0f;
            nextRefreshAt = 0f;
            noted.Clear();
            StoryQuestItemHost.DiscardPending();
            if (!StoryQuestItemHost.IsBound) StoryQuestItemView.Clear();
        }

        /// <summary>The local character's game saw the story acquire or consume a reviewed quest item (a member).</summary>
        internal static void Report(string itemId, StoryQuestItemTransition transition)
        {
            try
            {
                if (!TryGetClientSession(out SteamP2PManager transport, out ActorOperationSessionBinding session))
                    return;
                EnsureOutbox(transport, session);
                if (!outbox.TryEnqueue(itemId, transition, Time.realtimeSinceStartup, out _))
                    NoteOnce("full", "the quest-item report queue is full; the host's next record frame is the truth");
                nextTickAt = 0f;
            }
            catch (Exception ex) { Note("report", ex); }
        }

        internal static void Tick(float now)
        {
            if (now < nextTickAt) return;
            nextTickAt = now + TickSeconds;
            try
            {
                OnlineCoopManager online = OnlineCoopManager.Instance;
                if (online == null || !online.IsOnlineCoopEnabled || !MainGame.game_started ||
                    MainGame.game_starting || MainGame.me?.save == null)
                    return;
                if (online.IsHost) TickHost(now);
                else TickClient(now);
            }
            catch (Exception ex) { Note("tick", ex); }
        }

        // ------------------------------------------------------------------
        // Host

        private static void TickHost(float now)
        {
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            if (transport == null || session == null || session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId == 0UL || session.LocalActorSteamId != session.HostSteamId)
                return;
            if (!EnsureHostBound(transport, session)) return;

            bool frozen = SaveCutWriterGate.IsActive || SaveCutWriterGate.IsCheckpointHeld;
            int changed = StoryQuestItemHost.Process(frozen, IsCurrentReport, IsCurrentHostEvidence, now);
            int acknowledged = StoryQuestItemHost.ProcessedReportCount;
            foreach (string line in StoryQuestItemHost.TakeLog())
                CoopMod.Logger.LogInfo("[StoryQuestItem] " + line);
            if (changed > 0)
            {
                CoopMod.Logger.LogInfo("[StoryQuestItem] The story record is at revision " +
                    StoryQuestItemHost.Current.Revision + " (" + StoryQuestItemHost.Current.Count + " items)");
                QuestSideEffectSync.RequestStoryItemReconcile();
            }
            if (changed > 0 || acknowledged > 0)
            {
                BroadcastSet(transport, session);
                nextRefreshAt = now + RefreshSeconds;
            }
            else if (now >= nextRefreshAt)
            {
                nextRefreshAt = now + RefreshSeconds;
                StoryQuestItemRecord current = StoryQuestItemHost.Current;
                if (current != null && !current.IsEmpty) BroadcastSet(transport, session);
            }
        }

        private static bool EnsureHostBound(SteamP2PManager transport, ActorOperationSessionBinding session)
        {
            MainGame game = MainGame.me;
            HostBinding existing = host;
            if (existing != null && ReferenceEquals(existing.Transport, transport) &&
                ReferenceEquals(existing.Session, session) && ReferenceEquals(existing.Game, game) &&
                ReferenceEquals(existing.Save, game.save) && ReferenceEquals(existing.Slot, game.save_slot) &&
                existing.WorldGenerationId != 0UL &&
                existing.WorldGenerationId == transport.ActiveWorldGenerationId &&
                StoryQuestItemHost.IsBound)
                return true;

            bool sameGame = existing != null && ReferenceEquals(existing.Game, game) &&
                ReferenceEquals(existing.Save, game.save) && ReferenceEquals(existing.Slot, game.save_slot) &&
                StoryQuestItemHost.IsBound;
            if (!sameGame && StoryQuestItemHost.IsBound)
            {
                StoryQuestItemTipSource.Register(null);
                StoryQuestItemHost.Unbind();
                host = null;
            }
            Guid campaignId = Guid.Empty;
            StoryQuestItemRecord seed;
            if (game.save_slot != null &&
                CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(game.save_slot,
                    PlatformSpecific.GetSaveFolder(), out CheckpointNativeMaterializationReadReceipt receipt) &&
                receipt != null && receipt.Record != null)
            {
                campaignId = receipt.CampaignId;
                if (sameGame && StoryQuestItemHost.CampaignId == campaignId)
                {
                    // The same game in a new session: the live record is newer than any head.
                    seed = StoryQuestItemHost.Current;
                }
                else
                {
                    // Another game of this campaign, or the first look: the record is the one the head
                    // this game was opened from carries. Pending events from the earlier binding were
                    // discarded above, so they cannot stand in for the head this game opened from.
                    if (!TryReadHeadRecord(transport, session, receipt, campaignId, out seed)) return false;
                }
            }
            else
            {
                StoryQuestItemTipSource.Register(null);
                seed = sameGame && StoryQuestItemHost.CampaignId == Guid.Empty
                    ? StoryQuestItemHost.Current
                    : StoryQuestItemRecord.Empty(Guid.Empty);
            }

            var binding = new HostBinding
            {
                Transport = transport,
                Session = session,
                Game = game,
                Save = game.save,
                Slot = game.save_slot,
                CampaignId = campaignId,
                WorldGenerationId = transport.ActiveWorldGenerationId
            };
            host = binding;
            StoryQuestItemHost.Bind(session.LobbyId, session.HostSteamId, session.Epoch, seed, binding);
            if (campaignId != Guid.Empty)
            {
                Guid registered = campaignId;
                StoryQuestItemTipSource.Register(id => id == registered ? StoryQuestItemHost.Current : null);
            }
            Subscribe(transport);
            nextRefreshAt = 0f;
            CoopMod.Logger.LogInfo("[StoryQuestItem] Host record bound (" +
                (campaignId == Guid.Empty ? "session only" : "campaign " + campaignId) + ", revision " +
                seed.Revision + ", " + seed.Count + " items)");
            return true;
        }

        private static bool TryReadHeadRecord(SteamP2PManager transport, ActorOperationSessionBinding session,
            CheckpointNativeMaterializationReadReceipt receipt, Guid campaignId, out StoryQuestItemRecord record)
        {
            record = null;
            if (ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(transport, session,
                    out CampaignOperationBinding binding) != CampaignOperationBindingStatus.Bound ||
                binding?.AdmittedHead == null || binding.AdmittedHead.CampaignId != campaignId)
                return false;
            string root = CheckpointReplicaInstallStore.StoreRootPath(receipt.CatalogRoot, receipt.StoreId);
            if (!CampaignGrantAppendStore.TryReadTip(root, binding.AdmittedHead, out CampaignGrantTip tip,
                    out CampaignGrantAppendFailure failure) || tip?.Obligations == null ||
                tip.Obligations.CampaignId != campaignId)
            {
                NoteOnce("seed:" + failure, "the campaign head's story record could not be read (" + failure +
                    "); it is tried again, and nothing is recorded meanwhile");
                return false;
            }
            record = tip.Obligations.StoryItems;
            return record != null;
        }

        private static void Subscribe(SteamP2PManager transport)
        {
            if (ReferenceEquals(subscribedTransport, transport)) return;
            if (subscribedTransport != null)
                subscribedTransport.OnStateReceiverReadyReceived -= OnMemberReady;
            transport.OnStateReceiverReadyReceived -= OnMemberReady;
            transport.OnStateReceiverReadyReceived += OnMemberReady;
            subscribedTransport = transport;
        }

        // A member's game is ready for state: it gets the whole record now, so a joining or returning
        // player is matched to the story at join and not at the next refresh.
        private static void OnMemberReady(CSteamID peer, StateReceiverReady request)
        {
            try
            {
                HostBinding bound = host;
                if (bound == null || !ReferenceEquals(bound.Transport, subscribedTransport) ||
                    !StoryQuestItemHost.IsBound || peer == CSteamID.Nil)
                    return;
                SendSet(bound.Transport, bound.Session, peer);
            }
            catch (Exception ex) { Note("ready", ex); }
        }

        private static void BroadcastSet(SteamP2PManager transport, ActorOperationSessionBinding session)
        {
            foreach (CSteamID peer in transport.GetCurrentAdmittedRemotePeers())
                SendSet(transport, session, peer);
        }

        private static void SendSet(SteamP2PManager transport, ActorOperationSessionBinding session, CSteamID peer)
        {
            if (!StoryQuestItemHost.TryBuildSet(session.LobbyId, session.HostSteamId, session.Epoch,
                    peer.m_SteamID, out StoryQuestItemMessage message))
                return;
            transport.TrySendStoryQuestItemMessage(peer, message, session);
        }

        /// <summary>A member's report passed the transport's sender and session checks; the judge decides it.</summary>
        internal static void OnReportReceived(ulong sender, bool admitted, StoryQuestItemMessage report)
        {
            try
            {
                if (!admitted) return;
                if (!StoryQuestItemHost.Receive(sender, report))
                    NoteOnce("queue", "the quest-item report queue is full; the member repeats its reports");
                nextTickAt = 0f;
            }
            catch (Exception ex) { Note("receive", ex); }
        }

        /// <summary>
        /// Captures a host-local native inventory mutation against the exact current actor, producer,
        /// campaign, session, world and game/save binding. The event is revalidated before it changes the
        /// shared story record after any checkpoint hold.
        /// </summary>
        internal static bool TryCaptureHostObservation(Item owner, Item target, string itemId,
            StoryQuestItemTransition transition, MethodBase producer, out StoryQuestItemHostEvidence evidence)
        {
            evidence = null;
            HostBinding bound = host;
            if (!IsCurrentHostBinding(bound) || owner == null ||
                !StoryItemObservation.IsVerifiedNativeProducer(producer, transition) ||
                !StoryQuestItemPolicy.IsRecordItem(itemId) ||
                (transition == StoryQuestItemTransition.Acquired && (target == null || target.id != itemId)) ||
                (transition == StoryQuestItemTransition.Consumed && target != null))
                return false;

            ActorOperationSessionBinding session = bound.Session;
            evidence = new StoryQuestItemHostEvidence(bound, session.LocalActorSteamId,
                session.LobbyId, session.HostSteamId, session.Epoch, bound.WorldGenerationId,
                bound.CampaignId, itemId, transition, StoryQuestItemEvidenceKind.NativeHostProducer,
                sourceVerified: true, owner: owner, target: target);
            return evidence.IsValid;
        }

        /// <summary>
        /// Captures a completed host-settled acquisition by a remote actor. The supplied callback is
        /// evaluated synchronously while the native drop/claim lease is current; only its immutable
        /// actor/item/session/world/campaign receipt is queued. At processing time the actor and host
        /// binding are checked again, without requiring the collected drop or ended apply scope to survive.
        /// </summary>
        internal static bool TryObserveVerifiedRemoteAcquisition(ulong actorSteamId, string itemId,
            Func<bool> isSettlementCurrent)
        {
            try
            {
                HostBinding bound = host;
                if (!IsCurrentHostBinding(bound) || actorSteamId == 0UL ||
                    actorSteamId == bound.Session.HostSteamId || !StoryQuestItemPolicy.IsRecordItem(itemId) ||
                    isSettlementCurrent == null || !isSettlementCurrent() || !IsCurrentHostBinding(bound) ||
                    !bound.Transport.IsCurrentStoryQuestItemActor(bound.Session, actorSteamId))
                    return false;

                ActorOperationSessionBinding session = bound.Session;
                var evidence = new StoryQuestItemHostEvidence(bound, actorSteamId, session.LobbyId,
                    session.HostSteamId, session.Epoch, bound.WorldGenerationId, bound.CampaignId,
                    itemId, StoryQuestItemTransition.Acquired,
                    StoryQuestItemEvidenceKind.SettledRemoteAcquisition, sourceVerified: true);
                return StoryQuestItemHost.Observe(evidence, Time.realtimeSinceStartup);
            }
            catch (Exception ex)
            {
                Note("remote-settlement", ex);
                return false;
            }
        }

        private static bool IsCurrentHostBinding(HostBinding bound)
        {
            if (bound == null || !ReferenceEquals(host, bound) ||
                !ReferenceEquals(SteamP2PManager.ExistingInstance, bound.Transport) ||
                !ReferenceEquals(bound.Transport.WorldEntryAdmissionSession, bound.Session) ||
                bound.Session.Role != ActorOperationSessionRole.Host ||
                bound.Session.LocalActorSteamId == 0UL || bound.Session.LocalActorSteamId != bound.Session.HostSteamId ||
                !ReferenceEquals(MainGame.me, bound.Game) || !MainGame.game_started || MainGame.game_starting ||
                !ReferenceEquals(bound.Game.save, bound.Save) || !ReferenceEquals(bound.Game.save_slot, bound.Slot) ||
                bound.WorldGenerationId == 0UL ||
                !bound.Transport.IsActiveWorldGenerationIdCurrent(bound.WorldGenerationId) ||
                !StoryQuestItemHost.IsBound || StoryQuestItemHost.CampaignId != bound.CampaignId)
                return false;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            return online != null && online.IsOnlineCoopEnabled && online.IsHost;
        }

        private static bool IsCurrentReport(ulong sender, StoryQuestItemMessage report)
        {
            HostBinding bound = host;
            return IsCurrentHostBinding(bound) && report != null && report.ActorSteamId == sender &&
                report.MatchesSession(bound.Session.LobbyId, bound.Session.HostSteamId, bound.Session.Epoch) &&
                report.CampaignId == bound.CampaignId &&
                bound.Transport.IsCurrentStoryQuestItemActor(bound.Session, sender);
        }

        private static bool IsCurrentHostEvidence(StoryQuestItemHostEvidence evidence)
        {
            HostBinding bound = host;
            if (!IsCurrentHostBinding(bound) || evidence == null ||
                !ReferenceEquals(evidence.Origin, bound) || evidence.WorldGenerationId != bound.WorldGenerationId ||
                !evidence.MatchesSession(bound.Session.LobbyId, bound.Session.HostSteamId,
                    bound.Session.Epoch, bound.CampaignId))
                return false;
            if (evidence.Kind == StoryQuestItemEvidenceKind.SettledRemoteAcquisition)
                return bound.Transport.IsCurrentStoryQuestItemActor(bound.Session, evidence.ActorSteamId);
            return evidence.Kind == StoryQuestItemEvidenceKind.NativeHostProducer &&
                evidence.ActorSteamId == bound.Session.LocalActorSteamId && evidence.Owner != null &&
                QuestSideEffectSync.IsCurrentStoryItemEvidenceOwner(evidence.Owner, evidence.ItemId,
                    evidence.Transition);
        }

        // ------------------------------------------------------------------
        // Member

        private static bool TryGetClientSession(out SteamP2PManager transport, out ActorOperationSessionBinding session)
        {
            transport = SteamP2PManager.ExistingInstance;
            session = transport?.WorldEntryAdmissionSession;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            return transport != null && session != null && online != null && online.IsOnlineCoopEnabled &&
                !online.IsHost && session.Role == ActorOperationSessionRole.Client &&
                session.LocalActorSteamId != 0UL && session.LocalActorSteamId != session.HostSteamId;
        }

        private static void EnsureOutbox(SteamP2PManager transport, ActorOperationSessionBinding session)
        {
            if (outbox != null && ReferenceEquals(clientTransport, transport) && ReferenceEquals(clientSession, session))
                return;
            // A new session: what was about to be told to the old host is void, and so is the old host's record.
            // The first sequence rises with the clock because the host keeps each member's last for the whole
            // lobby session, which a member that left and came back can outlast.
            ulong milliseconds = (ulong)Math.Max(1L, (long)(DateTime.UtcNow -
                new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds);
            outbox = new StoryQuestItemOutbox(milliseconds << 12);
            clientTransport = transport;
            clientSession = session;
            clientCampaign = Guid.Empty;
            StoryQuestItemView.Clear();
        }

        private static void TickClient(float now)
        {
            if (!TryGetClientSession(out SteamP2PManager transport, out ActorOperationSessionBinding session)) return;
            EnsureOutbox(transport, session);
            if (outbox.Count == 0) return;
            Guid campaign = clientCampaign != Guid.Empty ? clientCampaign : TypedCampaignOrEmpty(transport, session);
            foreach (StoryQuestItemOutbox.Entry entry in outbox.TakeDue(now))
            {
                if (!StoryQuestItemMessage.TryCreateReport(session.LobbyId, session.HostSteamId, session.Epoch,
                        campaign, session.LocalActorSteamId, entry.Sequence, entry.ItemId, entry.Transition,
                        out StoryQuestItemMessage report))
                    break;
                if (!transport.TrySendStoryQuestItemMessage(new CSteamID(session.HostSteamId), report, session))
                    break;
            }
        }

        private static Guid TypedCampaignOrEmpty(SteamP2PManager transport, ActorOperationSessionBinding session)
        {
            try
            {
                return ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(transport, session,
                        out CampaignOperationBinding binding) == CampaignOperationBindingStatus.Bound &&
                    binding?.AdmittedHead != null
                    ? binding.AdmittedHead.CampaignId
                    : Guid.Empty;
            }
            catch (Exception) { return Guid.Empty; }
        }

        /// <summary>The exact lobby owner's record frame passed the transport's session checks (a member).</summary>
        internal static void OnSetReceived(SteamP2PManager transport, ActorOperationSessionBinding session,
            StoryQuestItemMessage set)
        {
            try
            {
                if (!TryGetClientSession(out SteamP2PManager current, out ActorOperationSessionBinding currentSession) ||
                    !ReferenceEquals(current, transport) || !ReferenceEquals(currentSession, session) ||
                    set == null || set.Kind != StoryQuestItemMessageKind.Set ||
                    !set.MatchesSession(session.LobbyId, session.HostSteamId, session.Epoch))
                    return;
                EnsureOutbox(transport, session);
                // A record is taken only for the campaign this member's own session binding (or an earlier
                // accepted record) names. A member with no campaign yet, such as a newcomer not enrolled, does
                // not adopt the host's: it would pin that campaign and apply its story state to a game that
                // is not part of it. The host repeats the record, so the next one after enrolment is taken.
                Guid known = clientCampaign != Guid.Empty ? clientCampaign : TypedCampaignOrEmpty(transport, session);
                if (set.CampaignId != known)
                {
                    NoteOnce("campaign", "the host's quest-item record names another campaign than this game's; it is ignored");
                    return;
                }
                outbox.Acknowledge(set.AckSequence);
                clientCampaign = set.CampaignId;
                if (StoryQuestItemView.TryInstallNewer(set.Record))
                    QuestSideEffectSync.RequestStoryItemReconcile();
            }
            catch (Exception ex) { Note("set", ex); }
        }

        // ------------------------------------------------------------------
        // Diagnostics

        private static void NoteOnce(string key, string message)
        {
            if (noted.Add(key)) CoopMod.Logger.LogWarning("[StoryQuestItem] " + message);
        }

        private static void Note(string step, Exception ex) =>
            NoteOnce("fault:" + step + ":" + ex.GetType().Name,
                "the " + step + " step failed unexpectedly (" + ex.GetType().Name + "); the inventory is unaffected");
    }
}
