using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class NativeCampaignBootstrapCoordinator
    {
        /// <summary>
        /// Mints the host checkpoint-transfer proof for one authenticated peer
        /// of the exact accepted new-game attempt: an admitted, unrefused
        /// entrant of the active published enrollment whose tuple and frozen
        /// roster are this attempt's. The released world is required only at
        /// source admission, so an entrant that asks as soon as it hears the
        /// H2 notice keeps a row until the host's release completes.
        /// </summary>
        internal static bool TryCaptureH2CheckpointTransferAdmission(
            SteamP2PManager transport, ulong peer, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt,
            out INativeBootstrapCheckpointTransferAdmission admission)
        {
            admission = null;
            NativeBootstrapEnrollmentCoordinator.HostEnrollment enrollment =
                NativeBootstrapEnrollmentCoordinator.ActiveHost;
            if (transport == null || session == null || attempt == null ||
                peer == 0UL || session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != session.HostSteamId ||
                peer == session.HostSteamId || !attempt.IsNewGame ||
                !string.IsNullOrEmpty(attempt.SaveSlotName) ||
                !attempt.MatchesSession(session) || !attempt.Contains(peer) ||
                enrollment == null ||
                enrollment.State != NativeBootstrapEnrollmentCoordinator.HostState.Published ||
                enrollment.H2Reference == null ||
                !NativeBootstrapEnrollmentAttempt.TryCreate(attempt.LobbyId,
                    attempt.HostSteamId, attempt.SessionEpoch, attempt.WorldGenerationId,
                    attempt.LoadId, attempt.Roster,
                    out NativeBootstrapEnrollmentAttempt tuple) ||
                tuple == null || !enrollment.Attempt.SameIdentity(tuple))
                return false;
            var candidate = new ReleasedH2CheckpointTransferAdmission(transport, session,
                attempt, enrollment, peer);
            if (!candidate.IsPeerCurrent()) return false;
            admission = candidate;
            return true;
        }

        /// <summary>
        /// The released new-game world of this exact host session as the
        /// campaign source of a running join: it is still the live world of
        /// this transport, session, world generation and campaign. Passive.
        /// </summary>
        internal static bool TryCaptureReleasedWorldRunningJoinSource(
            SteamP2PManager transport, ActorOperationSessionBinding session,
            ulong generationId, Guid campaignId,
            out IReleasedWorldRunningJoinSource source)
        {
            source = null;
            NativeBootstrapReleasedHostWorld record = PublishedReleasedHostWorld;
            if (record == null || !record.IsRunningJoinSourcePassiveCurrent(transport,
                    session, generationId, campaignId))
                return false;
            source = new ReleasedWorldRunningJoinSource(record, transport, session,
                generationId, campaignId);
            return true;
        }

        /// <summary>
        /// The only implementation of the released-world running-join source.
        /// It binds one exact released record and never adopts a successor.
        /// </summary>
        private sealed class ReleasedWorldRunningJoinSource : IReleasedWorldRunningJoinSource
        {
            private readonly NativeBootstrapReleasedHostWorld record;
            private readonly SteamP2PManager transport;
            private readonly ActorOperationSessionBinding session;
            private readonly ulong generationId;
            private readonly Guid campaignId;

            internal ReleasedWorldRunningJoinSource(NativeBootstrapReleasedHostWorld ownedRecord,
                SteamP2PManager ownedTransport, ActorOperationSessionBinding ownedSession,
                ulong ownedGenerationId, Guid ownedCampaignId)
            {
                record = ownedRecord;
                transport = ownedTransport;
                session = ownedSession;
                generationId = ownedGenerationId;
                campaignId = ownedCampaignId;
            }

            public Guid CampaignId => campaignId;

            public bool IsCurrent()
            {
                try
                {
                    return IsPassiveCurrent() && record.IsCurrent() && IsPassiveCurrent();
                }
                catch (Exception) { return false; }
            }

            public bool IsPassiveCurrent()
            {
                try
                {
                    return record != null && record.IsRunningJoinSourcePassiveCurrent(
                        transport, session, generationId, campaignId);
                }
                catch (Exception) { return false; }
            }

            public bool TryGetStorage(out string catalogRoot, out Guid storageCampaignId,
                out Guid storeId, out ulong selectionGeneration)
            {
                catalogRoot = null;
                storageCampaignId = Guid.Empty;
                storeId = Guid.Empty;
                selectionGeneration = 0UL;
                ActiveCampaignSelectionRecord selection = record?.Selection;
                if (selection == null || !IsPassiveCurrent() ||
                    selection.CampaignId != campaignId || selection.StoreId != record.StoreId)
                    return false;
                catalogRoot = record.CatalogRoot;
                storageCampaignId = campaignId;
                storeId = selection.StoreId;
                selectionGeneration = selection.Generation;
                return true;
            }

            public bool HasSameSource(IReleasedWorldRunningJoinSource other) =>
                other is ReleasedWorldRunningJoinSource exact &&
                ReferenceEquals(exact.record, record) &&
                ReferenceEquals(exact.transport, transport) &&
                ReferenceEquals(exact.session, session) &&
                exact.generationId == generationId && exact.campaignId == campaignId;
        }

        /// <summary>
        /// The only implementation of the bootstrap checkpoint-transfer proof.
        /// Peer checks bind the published enrollment and the entrant's slot;
        /// attempt checks bind, once, the released world of this exact attempt
        /// that publishes the same H2.
        /// </summary>
        private sealed class ReleasedH2CheckpointTransferAdmission :
            INativeBootstrapCheckpointTransferAdmission
        {
            private readonly SteamP2PManager transport;
            private readonly ActorOperationSessionBinding session;
            private readonly WorldEntryLoadAttempt attempt;
            private readonly NativeBootstrapEnrollmentCoordinator.HostEnrollment enrollment;
            private readonly CampaignRevisionReference h2Reference;
            private readonly ulong peer;
            private NativeBootstrapReleasedHostWorld boundRecord;

            internal ReleasedH2CheckpointTransferAdmission(SteamP2PManager ownedTransport,
                ActorOperationSessionBinding ownedSession,
                WorldEntryLoadAttempt ownedAttempt,
                NativeBootstrapEnrollmentCoordinator.HostEnrollment ownedEnrollment,
                ulong ownedPeer)
            {
                transport = ownedTransport;
                session = ownedSession;
                attempt = ownedAttempt;
                enrollment = ownedEnrollment;
                h2Reference = ownedEnrollment.H2Reference;
                peer = ownedPeer;
            }

            public CampaignRevisionReference H2Reference => h2Reference;

            public bool IsPeerCurrent()
            {
                try
                {
                    return IsPeerPassiveCurrent() && enrollment.IsCurrent() &&
                        IsPeerPassiveCurrent();
                }
                catch (Exception) { return false; }
            }

            public bool IsPeerPassiveCurrent()
            {
                try
                {
                    return IsEnrollmentPassiveCurrent() &&
                        enrollment.TryGetSlot(peer,
                            out NativeBootstrapEnrollmentCoordinator.EntrantSlot slot) &&
                        slot.Admission != null && !slot.RefusedAfterAdmission.HasValue;
                }
                catch (Exception) { return false; }
            }

            public bool IsAttemptCurrent()
            {
                try
                {
                    if (!IsEnrollmentPassiveCurrent()) return false;
                    NativeBootstrapReleasedHostWorld record = Volatile.Read(ref boundRecord) ??
                        PublishedReleasedHostWorld;
                    if (record == null || !record.MatchesServeScope(transport, session,
                            attempt) || !h2Reference.Equals(record.H2Reference) ||
                        !record.IsCurrent() || !enrollment.IsCurrent())
                        return false;
                    NativeBootstrapReleasedHostWorld bound =
                        Interlocked.CompareExchange(ref boundRecord, record, null);
                    return (bound == null || ReferenceEquals(bound, record)) &&
                        IsAttemptPassiveCurrent();
                }
                catch (Exception) { return false; }
            }

            public bool IsAttemptPassiveCurrent()
            {
                try
                {
                    NativeBootstrapReleasedHostWorld record = Volatile.Read(ref boundRecord);
                    return record != null && IsEnrollmentPassiveCurrent() &&
                        IsPublishedReleasedHostWorld(record) &&
                        record.MatchesServeScope(transport, session, attempt) &&
                        h2Reference.Equals(record.H2Reference);
                }
                catch (Exception) { return false; }
            }

            public bool HasSameAttemptSource(
                INativeBootstrapCheckpointTransferAdmission other)
            {
                var exact = other as ReleasedH2CheckpointTransferAdmission;
                NativeBootstrapReleasedHostWorld record = Volatile.Read(ref boundRecord);
                return exact != null && record != null &&
                    ReferenceEquals(Volatile.Read(ref exact.boundRecord), record) &&
                    ReferenceEquals(exact.transport, transport) &&
                    ReferenceEquals(exact.session, session) &&
                    ReferenceEquals(exact.attempt, attempt) &&
                    ReferenceEquals(exact.enrollment, enrollment) &&
                    h2Reference.Equals(exact.h2Reference);
            }

            public bool TryGetReleasedStorage(out string catalogRoot, out Guid campaignId,
                out Guid storeId, out ulong selectionGeneration)
            {
                catalogRoot = null;
                campaignId = Guid.Empty;
                storeId = Guid.Empty;
                selectionGeneration = 0UL;
                NativeBootstrapReleasedHostWorld record = Volatile.Read(ref boundRecord);
                ActiveCampaignSelectionRecord selection = record?.Selection;
                if (record == null || selection == null || !IsAttemptPassiveCurrent() ||
                    selection.CampaignId != record.CampaignId ||
                    selection.StoreId != record.StoreId ||
                    record.CampaignId != h2Reference.CampaignId)
                    return false;
                catalogRoot = record.CatalogRoot;
                campaignId = record.CampaignId;
                storeId = selection.StoreId;
                selectionGeneration = selection.Generation;
                return true;
            }

            public bool AcknowledgePublished() =>
                IsPeerPassiveCurrent() &&
                NativeBootstrapEnrollmentCoordinator.TryAcknowledgePublished(enrollment,
                    peer);

            // The published enrollment still owns this exact attempt on this
            // exact transport session.
            private bool IsEnrollmentPassiveCurrent() =>
                ReferenceEquals(NativeBootstrapEnrollmentCoordinator.ActiveHost,
                    enrollment) &&
                enrollment.State == NativeBootstrapEnrollmentCoordinator.HostState.Published &&
                h2Reference != null && h2Reference.Equals(enrollment.H2Reference) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt);
        }
    }
}
