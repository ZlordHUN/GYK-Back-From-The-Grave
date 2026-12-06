using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;
using InventorySnapshot = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.Snapshot;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;
using InventoryDropEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.DropEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private readonly InventorySnapshotV2ReceiveLane snapshotReceiveLane =
            new InventorySnapshotV2ReceiveLane();

        // The receive lease and its passive predicate are shared with
        // SnapshotSend/SnapshotApply and live in
        // InventorySync.SnapshotReceiveLease.cs.

        private sealed class PreparedWgoInventory
        {
            internal InventoryWgoEntry Entry;
            internal WorldGameObject Target;
            internal SnapshotTargetRegistrationPin TargetRegistration;
            internal byte[] ItemContentDigest;
            internal Item TargetData;
            internal List<Item> TargetInventory;
            internal List<Item> TargetSecondaryInventory;
            internal string TargetFingerprint;
            internal bool CampaignChestItemTree;
            internal Item Item;
        }

        private sealed class SnapshotTargetRegistrationPin
        {
            internal WGORegistry Registry;
            internal long RegistryRevision;
            internal long UniqueId;
            internal bool Registered;
            internal List<WorldGameObject> WorldMapObjects;
            internal WorldGameObject[] WorldMapObjectSnapshot;
            internal string ObjId;
            internal string CustomTag;
        }

        private sealed class PreparedSnapshotItems
        {
            internal readonly Dictionary<InventoryWgoEntry, PreparedWgoInventory> Wgo =
                new Dictionary<InventoryWgoEntry, PreparedWgoInventory>();
            internal readonly List<Item> Drops = new List<Item>();
            // Entries of a typed session whose worker custody did not hold.
            // They are installed like any other entry; the list only feeds
            // the count and the log once the snapshot has completed
            // (InventorySync.SnapshotWorkerCustody.cs).
            internal readonly List<SnapshotWorkerCustodyObservation>
                WorkerCustodyObservations = new List<SnapshotWorkerCustodyObservation>();
        }

        private void OnInventorySyncReceived(CSteamID senderID, byte[] payload)
        {
            if (capturingReceiverBaseline || applyingReceiverBaseline)
                return;
            ReceiveInventorySnapshot(senderID, payload, null, null);
        }

        private InventoryBaselineApplyResult ReceiveInventorySnapshot(
            CSteamID senderID,
            byte[] payload,
            StateBaselineMessage baselineOffer,
            Func<bool> baselineReady)
        {
            bool baselineMode = baselineOffer != null;
            if (!isSyncEnabled || (baselineMode && baselineReady == null))
                return DeferInventoryBaseline(baselineOffer, "inventory sync is off");

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled ||
                payload == null || payload.Length == 0 || payload.Length > MaxPayloadBytes)
                return DeferInventoryBaseline(baselineOffer,
                    "online play is off or the payload size is out of bounds");

            if (payload[0] == InventoryOperationV3Codec.Version)
            {
                if (!baselineMode)
                    HandleChestPayload(senderID, payload);
                return InventoryBaselineApplyResult.Deferred;
            }

            // Bind transport direction and live references before the
            // native-free frame decoder. v2 has no wire session epoch, so this
            // fences only the current local receive lifetime.
            if (!TryCaptureSnapshotReceiveLease(
                    senderID,
                    onlineCoop,
                    out SnapshotReceiveLease receiveLease) ||
                !IsSnapshotReceiveLeaseCurrent(receiveLease))
                return DeferInventoryBaseline(baselineOffer, "no current receive session for the host");

            if (baselineMode &&
                (!baselineOffer.IsSnapshot ||
                 baselineOffer.SnapshotKind != StateBaselineKind.InventorySnapshot ||
                 baselineOffer.Sequence > uint.MaxValue || receiveLease.LocalIsHost ||
                 senderID.m_SteamID != receiveLease.Session.HostSteamId ||
                 !baselineOffer.Request.MatchesSession(receiveLease.Session) ||
                 baselineOffer.Request.ActorSteamId != receiveLease.Session.LocalActorSteamId ||
                 !baselineReady()))
                return DeferInventoryBaseline(baselineOffer,
                    "the offer is not for this player and session, or readiness ended");

            InventorySnapshot snapshot;
            try
            {
                snapshot = DeserializeSnapshot(payload);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[InventorySync] Failed to parse snapshot: {ex.Message}");
                return InventoryBaselineApplyResult.Deferred;
            }

            if (baselineMode &&
                (!InventorySnapshotV2Codec.TryDecodeFullHostBaseline(
                    payload, receiveLease.Session.HostSteamId, out InventorySnapshot exactBaseline) ||
                 exactBaseline.Sequence != (uint)baselineOffer.Sequence ||
                 exactBaseline.OriginSteamId != receiveLease.Session.HostSteamId ||
                 !PayloadEquals(payload, baselineOffer.CopyPayload()) ||
                 !baselineReady()))
                return DeferInventoryBaseline(baselineOffer,
                    "the offer is not an exact full host image for its sequence");

            if (!IsSnapshotReceiveLeaseCurrent(receiveLease) ||
                !InventorySnapshotV2Admission.TryAdmitDecoded(
                    snapshot,
                    senderID.m_SteamID,
                    receiveLease.Session.LocalActorSteamId))
            {
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Rejected snapshot with mismatched sender identity or direction.");
                return InventoryBaselineApplyResult.Deferred;
            }

            if (receiveLease.LocalIsHost && snapshot.HasDrops)
            {
                if (reportedRejectedClientDropPeers.Add(senderID.m_SteamID))
                {
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Rejected client-authored campaign " +
                        $"drop snapshot from {senderID.m_SteamID}");
                }
                return InventoryBaselineApplyResult.Deferred;
            }

            if (!InventorySnapshotV2ReceiveFlow.TryValidateUniqueTargets(snapshot))
            {
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Rejected snapshot with duplicate campaign targets.");
                return InventoryBaselineApplyResult.Deferred;
            }

            // Reject every installable campaign Item tree before native
            // constructors or callback-capable deserialization can run.
            // Legacy personal/toolbar projections are intentionally ignored.
            if (!TryValidateSnapshotItemTrees(snapshot))
            {
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Rejected snapshot with malformed or unclassified Item JSON: " +
                    (lastItemTreeRefusal ?? "no item reason was reported"));
                return InventoryBaselineApplyResult.Deferred;
            }

            if (baselineMode && IsStaleSnapshot(snapshot))
                return InventoryBaselineApplyResult.Stale;

            InventoryBaselineCensus baselineCensus = null;
            if (baselineMode)
            {
                // The offer is the host's, for this player and session (checked
                // above). While this player's keeper is held for the starting
                // world data, a change waiting here was made by the game running
                // on this copy, never by the player, and it cannot be sent before
                // this baseline lands; waiting for it stalled the join until the
                // host gave up (live 12-04). The host's image replaces it.
                if (HasPendingExplicitLocalChanges() && IsLocalKeeperHeldForStartingWorld())
                    DropHeldKeeperLocalChanges();
                if (HasPendingExplicitLocalChanges())
                    return DeferInventoryBaseline(baselineOffer,
                        "local container changes are still waiting to reach the host");
                if (!TryCaptureInventoryBaselineCensus(
                        snapshot,
                        receiveLease,
                        () => IsSnapshotReceiveLeasePassiveCurrent(receiveLease),
                        out baselineCensus))
                    return DeferInventoryBaseline(baselineOffer,
                        "this game's containers do not match the offer: " +
                        (lastBaselineCensusRefusal ?? "no reason was recorded"));
            }

            if (!TryReserveSnapshotSequence(snapshot, receiveLease))
            {
                if (!baselineMode)
                    NoteLiveSnapshotNotInstalled(snapshot,
                        IsStaleSnapshot(snapshot) ? "stale sequence" : "sequence reservation");
                return baselineMode && IsStaleSnapshot(snapshot)
                    ? InventoryBaselineApplyResult.Stale
                    : DeferInventoryBaseline(baselineOffer, "its sequence could not be reserved");
            }

            bool operationCommitted = false;
            try
            {
                HashSet<string> pendingKeys = null;
                bool hasPendingClientChanges = !receiveLease.LocalIsHost &&
                                               HasPendingExplicitLocalChanges();
                if (baselineMode && hasPendingClientChanges)
                    return DeferInventoryBaseline(baselineOffer,
                        "local container changes are still waiting to reach the host");
                bool bootstrapClientChanges = hasPendingClientChanges &&
                                              !hasHostBaseline;
                bool flushClientChanges = hasPendingClientChanges && hasHostBaseline;
                Dictionary<string, ulong> bootstrapDirtyGenerations = null;
                if (bootstrapClientChanges)
                {
                    // Before the first host baseline, local container contents
                    // can be a stale transferred clone. The host's bootstrap
                    // image is canonical; do not send or exclude it. Pin the
                    // exact dirty generations and retire only those unchanged
                    // generations after successful current publication.
                    bootstrapDirtyGenerations =
                        new Dictionary<string, ulong>(StringComparer.Ordinal);
                    foreach (KeyValuePair<string, ulong> pair in
                             locallyMutatedWgoKeyGenerations)
                        bootstrapDirtyGenerations[pair.Key] = pair.Value;
                }
                else if (flushClientChanges)
                {
                    pendingKeys = new HashSet<string>(
                        locallyMutatedWgoKeys,
                        StringComparer.Ordinal);
                    if (!InventorySnapshotV2ReceiveFlow.ExcludePendingClientKeys(
                            snapshot,
                            pendingKeys))
                        return InventoryBaselineApplyResult.Deferred;
                }

                Dictionary<string, string> postFlushPendingBaselines = null;
                string seededLastSentFingerprint = null;
                string installStage = "before prepare";
                bool completed = InventorySnapshotV2ReceiveFlow.TryRun(
                    () => IsSnapshotReceiveOperationCurrent(snapshot, receiveLease),
                    () =>
                    {
                        installStage = "prepare";
                        if (!TryPrepareSnapshotItems(
                                snapshot,
                                receiveLease,
                                () => IsSnapshotReceiveOperationCurrent(snapshot, receiveLease),
                                requireExactTargets: baselineMode,
                                out PreparedSnapshotItems prepared))
                            return null;
                        return prepared;
                    },
                    prepared =>
                    {
                        installStage = "pre-apply check";
                        if (baselineMode)
                        {
                            if (HasPendingExplicitLocalChanges() || !baselineReady() ||
                                !IsInventoryBaselineCensusStillCompatible(
                                    snapshot, receiveLease, baselineCensus, baselineReady))
                                return false;
                            return IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) &&
                                IsSnapshotCampaignHeadCurrent(receiveLease) &&
                                !HasPendingExplicitLocalChanges();
                        }
                        if (!flushClientChanges)
                        {
                            installStage = "apply";
                            return true;
                        }
                        if (!SendLocalSnapshot(
                                forceSend: true,
                                forceFullSnapshot: false,
                                receiveLease,
                                snapshot,
                                callerIsCurrent: () =>
                                    IsSnapshotCampaignHeadCurrent(receiveLease)) ||
                            !IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) ||
                            !IsSnapshotCampaignHeadCurrent(receiveLease))
                            return false;
                        postFlushPendingBaselines = CapturePendingClientBaselines(
                            pendingKeys,
                            () => IsSnapshotReceiveOperationCurrent(snapshot, receiveLease));
                        if (postFlushPendingBaselines == null)
                            return false;
                        hasPendingImmediateSend = false;
                        installStage = "apply";
                        return true;
                    },
                    prepared => ApplySnapshot(
                        snapshot, prepared, receiveLease, requireExactWgoRows: baselineMode),
                    prepared =>
                    {
                        installStage = "post-apply check";
                        // Publication and relay are part of the same admitted
                        // operation. This early read prevents known-stale work;
                        // terminal checks below run after callback-capable relay
                        // and fingerprint readers.
                        if (!IsSnapshotCampaignHeadCurrent(receiveLease))
                            return false;
                        if (baselineMode)
                        {
                            // Each refusal names itself for the joining player's
                            // log (live 12-04: seventeen offers in a row ended
                            // here with no reason). Never part of a decision.
                            lastBaselinePostApplyRefusal = null;
                            if (HasPendingExplicitLocalChanges())
                                return RefuseBaselinePostApply("local container changes appeared after the install");
                            if (!IsInventoryBaselineProjectionCurrent(
                                    snapshot, prepared, receiveLease, baselineCensus, baselineReady))
                                return RefuseBaselinePostApply(null);
                            if (!TryBuildLastSentFingerprint(
                                    snapshot, receiveLease, out seededLastSentFingerprint))
                                return RefuseBaselinePostApply("the installed containers could not be fingerprinted");
                            if (!baselineReady())
                                return RefuseBaselinePostApply("readiness ended during the install");
                            if (HasPendingExplicitLocalChanges())
                                return RefuseBaselinePostApply("local container changes appeared after the install");
                            if (!IsSnapshotReceiveLeasePassiveCurrent(receiveLease) ||
                                !IsSnapshotReceiveOperationPassiveCurrent(snapshot, receiveLease))
                                return RefuseBaselinePostApply("the receive session changed during the install");
                            if (baselineCensus?.CurrentProof == null ||
                                !IsSnapshotCaptureProofCurrentForPhase(
                                    baselineCensus.CurrentProof))
                                return RefuseBaselinePostApply("the world changed after the installed containers were read back");
                            if (baselineCensus.NativeContentPins?.IsCurrent() != true)
                                return RefuseBaselinePostApply("a read-back container changed after it was read");
                            if (!IsSnapshotCampaignHeadCurrent(receiveLease))
                                return RefuseBaselinePostApply("the campaign head changed during the install");
                            if (!IsSnapshotReceiveLeasePassiveCurrent(receiveLease) ||
                                !IsSnapshotReceiveOperationPassiveCurrent(snapshot, receiveLease))
                                return RefuseBaselinePostApply("the receive session changed during the install");
                            if (HasPendingExplicitLocalChanges())
                                return RefuseBaselinePostApply("local container changes appeared after the install");
                            return true;
                        }
                        if (receiveLease.LocalIsHost)
                        {
                            // Carry failed-rebroadcast responsibility into a
                            // later host send as well as the just-installed
                            // rows. CaptureSnapshot's cheap WGO fingerprint
                            // can already equal its new local data after apply.
                            var relayKeys = new HashSet<string>(
                                locallyMutatedWgoKeys,
                                StringComparer.Ordinal);
                            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
                            {
                                InventoryWgoEntry entry = snapshot.WgoEntries[i];
                                if (entry != null && !entry.IsLocalPlayerInventory)
                                    relayKeys.Add(entry.Key);
                            }
                            bool sent;
                            try
                            {
                                sent = SendLocalSnapshot(
                                    forceSend: relayKeys.Count > 0,
                                    forceFullSnapshot: false,
                                    receiveLease,
                                    snapshot,
                                    relayKeys,
                                    callerIsCurrent: () =>
                                        IsSnapshotCampaignHeadCurrent(receiveLease));
                            }
                            catch (Exception ex)
                            {
                                sent = false;
                                CoopMod.Logger.LogWarning(
                                    $"[InventorySync] Failed to relay accepted inventory snapshot: {ex.Message}");
                            }

                            if (sent &&
                                IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) &&
                                IsSnapshotCampaignHeadCurrent(receiveLease))
                                return true;

                            // If the captured operation is still live, retain
                            // explicit send responsibility for every installed
                            // campaign key. A failed relay must not be lost just
                            // because the cheap fingerprint now matches the
                            // locally installed value.
                            if (!IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) ||
                                !IsSnapshotCampaignHeadCurrent(receiveLease))
                                return false;
                            foreach (string key in relayKeys)
                            {
                                if (!string.IsNullOrEmpty(key))
                                    MarkLocallyMutatedKey(key);
                            }
                            if (relayKeys.Count > 0)
                                hasPendingImmediateSend = true;
                            return false;
                        }

                        // The bootstrap host image superseded the stale local
                        // clone. Reset prior send de-duplication state instead
                        // of fingerprinting unrelated pre-baseline contents.
                        if (bootstrapClientChanges)
                        {
                            seededLastSentFingerprint = string.Empty;
                            return IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) &&
                                IsSnapshotCampaignHeadCurrent(receiveLease);
                        }

                        if (!IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) ||
                            !TryBuildLastSentFingerprint(
                                snapshot,
                                receiveLease,
                                out seededLastSentFingerprint))
                            return false;
                        return IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) &&
                            IsSnapshotCampaignHeadCurrent(receiveLease);
                    },
                    prepared =>
                    {
                        installStage = "publish";
                        ReceiverBaselineLifetime baselineLifetime = null;
                        if (baselineMode)
                        {
                            if (HasPendingExplicitLocalChanges() || !baselineReady() ||
                                !IsSnapshotReceiveLeaseCurrent(receiveLease) ||
                                !IsSnapshotReceiveOperationPassiveCurrent(snapshot, receiveLease))
                                return false;
                        }
                        bool hasPreparedDropCustody =
                            TryPrepareHostAcceptedDropCustody(
                                snapshot, receiveLease,
                                out HostAcceptedDropCustody preparedDropCustody);
                        // Historical ordinary v2 receipts may contain legacy
                        // drop selectors without a registered native identity.
                        // They can still install through the existing path, but
                        // never acquire omission authority from that receipt.
                        // A targeted baseline requires exact registration proof.
                        if (!hasPreparedDropCustody && baselineMode)
                            return false;
                        if (!hasPreparedDropCustody)
                            preparedDropCustody = null;

                        if (baselineMode)
                        {
                            // Finish all callback-capable readiness and host-peer
                            // lifetime queries before the exact final readback.
                            // The complete census proof below then serves as the
                            // passive terminal fence immediately before publish.
                            if (!baselineReady() || HasPendingExplicitLocalChanges() ||
                                !IsSnapshotReceiveLeaseCurrent(receiveLease) ||
                                !IsSnapshotReceiveOperationPassiveCurrent(
                                    snapshot, receiveLease) ||
                                !hasPreparedDropCustody)
                                return false;

                            baselineLifetime = CreateReceiverBaselineLifetime(
                                receiveLease, baselineCensus?.CurrentProof?.Registry);
                            if (!baselineLifetime.IsCurrent(this)) return false;

                            if (!IsInventoryBaselineProjectionCurrent(
                                    snapshot, prepared, receiveLease, baselineCensus,
                                    () => true) ||
                                HasPendingExplicitLocalChanges() ||
                                !IsSnapshotReceiveLeasePassiveCurrent(receiveLease) ||
                                !IsSnapshotReceiveOperationPassiveCurrent(
                                    snapshot, receiveLease) ||
                                baselineCensus?.CurrentProof == null ||
                                !IsSnapshotCaptureProofCurrentForPhase(
                                    baselineCensus.CurrentProof) ||
                                !ReferenceEquals(WGORegistry.Instance,
                                    baselineCensus.CurrentProof.Registry))
                                return false;
                        }

                        // Everything above may call host readiness, projection,
                        // fingerprint or custody readers. Read the typed head
                        // after those callbacks, then revalidate baseline proof
                        // and content pins with callback-free checks before cursor
                        // publication.
                        if (!IsSnapshotCampaignHeadCurrent(receiveLease))
                            return false;
                        if (baselineMode &&
                            (HasPendingExplicitLocalChanges() ||
                             baselineCensus?.CurrentProof == null ||
                             !IsSnapshotCaptureProofCurrentForPhase(
                                 baselineCensus.CurrentProof) ||
                             baselineCensus.NativeContentPins?.IsCurrent() != true ||
                             baselineLifetime?.IsPassiveCurrent(this) != true ||
                             !IsSnapshotReceiveLeasePassiveCurrent(receiveLease) ||
                             !IsSnapshotReceiveOperationPassiveCurrent(
                                 snapshot, receiveLease) ||
                             HasPendingExplicitLocalChanges()))
                            return false;
                        if (!baselineMode &&
                            (!IsSnapshotReceiveLeasePassiveCurrent(receiveLease) ||
                             !IsSnapshotReceiveOperationPassiveCurrent(
                                 snapshot, receiveLease)))
                            return false;

                        suppressSendUntil = Time.realtimeSinceStartup + EchoSuppressSeconds;
                        bool published = InventorySnapshotV2ReceiveFlow.TryPublish(
                            snapshot,
                            receiveLease.LocalIsHost,
                            hostBaselineWgoFingerprints,
                            ref hostBaselineDropsFingerprint,
                            ref hasHostBaseline,
                            postFlushPendingBaselines,
                            lastReceivedSequenceByOrigin,
                            snapshotReceiveLane,
                            receiveLease.Session.Epoch,
                            receiveLease.ReceiveOperationGeneration,
                            seededLastSentFingerprint,
                            ref lastSentFingerprint);
                        if (published && preparedDropCustody != null)
                            hostAcceptedDropCustody = preparedDropCustody;
                        if (published && baselineMode)
                            receiverBaselineLifetime = baselineLifetime;
                        // The snapshot has completed, so every entry was
                        // installed: the ones whose worker custody did not
                        // hold are counted and logged now, never while
                        // preparing. Counting and logging read no lease
                        // state that can run a callback.
                        if (published)
                            RecordSnapshotWorkerCustodyObservations(
                                snapshot,
                                receiveLease,
                                prepared.WorkerCustodyObservations);
                        return published;
                    },
                    out PreparedSnapshotItems _);
                operationCommitted = completed;
                if (!completed && !baselineMode)
                    NoteLiveSnapshotNotInstalled(snapshot, installStage);
                if (!completed && baselineMode)
                    DeferInventoryBaseline(baselineOffer, "the install stopped at: " + installStage +
                        (installStage == "post-apply check" && !string.IsNullOrEmpty(lastBaselinePostApplyRefusal)
                            ? " (" + lastBaselinePostApplyRefusal + ")"
                            : string.Empty));
                if (completed && baselineMode)
                {
                    NoteInventoryBaselineApplied(baselineOffer.Sequence,
                        snapshot.WgoEntries.Count, baselineCensus?.NotOfferedHere ?? 0);
                    return InventoryBaselineApplyResult.Applied;
                }
                if (completed && bootstrapDirtyGenerations != null)
                {
                    foreach (KeyValuePair<string, ulong> pair in
                             bootstrapDirtyGenerations)
                    {
                        if (locallyMutatedWgoKeyGenerations.TryGetValue(
                                pair.Key,
                                out ulong currentGeneration) &&
                            currentGeneration == pair.Value)
                        {
                            locallyMutatedWgoKeys.Remove(pair.Key);
                            locallyMutatedWgoKeyGenerations.Remove(pair.Key);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[InventorySync] Failed to apply snapshot: {ex.Message}");
            }
            finally
            {
                if (!operationCommitted)
                    ReleaseFailedSnapshotReceiveOperation(snapshot, receiveLease);
            }
            return InventoryBaselineApplyResult.Deferred;
        }

        // Every way a host inventory baseline is put off. A live snapshot
        // (no offer) returns Deferred exactly as before and logs nothing here.
        private InventoryBaselineApplyResult DeferInventoryBaseline(
            StateBaselineMessage offer, string reason)
        {
            if (offer != null)
                NoteInventoryBaselineDeferred(offer.Sequence, reason);
            return InventoryBaselineApplyResult.Deferred;
        }

        private bool TryCaptureSnapshotReceiveLease(
            CSteamID sender,
            OnlineCoopManager online,
            out SnapshotReceiveLease lease)
        {
            lease = null;
            var transport = SteamP2PManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            object subscriptionCycle = receiverSubscriptionCycle;
            if (online == null || transport == null || lobby == null ||
                !isActiveAndEnabled || !ReferenceEquals(InventorySync.Instance, this) ||
                subscriptionCycle == null ||
                !ReferenceEquals(receiverSubscriptionTransport, transport) ||
                !online.IsOnlineCoopEnabled || !SteamManager.Initialized || !lobby.IsInLobby ||
                !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session) ||
                session == null || session.LobbyId == 0 || session.HostSteamId == 0 ||
                session.LocalActorSteamId == 0 ||
                !transport.IsStateReceiverSessionBound(session))
                return false;

            bool localIsHost = session.Role == ActorOperationSessionRole.Host;
            if ((!localIsHost && session.Role != ActorOperationSessionRole.Client) ||
                online.IsHost != localIsHost)
                return false;

            // Pin live state and the exact admission incarnation before Steam
            // membership/owner/account queries can run callbacks. The v2 frame
            // has no wire epoch; this only fences the current local receive.
            var game = MainGame.me;
            GameSave save = game?.save;
            object worldRoot = game?.world_root;
            WorldGameObject capturedMainPlayer = game?.player;
            WorldGameObject registeredLocalActor = online.LocalPlayerComponent?.wgo;
            DropsList dropList = DropsList.me;
            List<DropResGameObject> dropObjects = dropList?.drops;
            ulong characterSessionGeneration = SteamIdCharacterResolver.SessionGeneration;
            if (!MainGame.game_started || game == null || save == null || worldRoot == null ||
                capturedMainPlayer == null ||
                (registeredLocalActor != null &&
                 !ReferenceEquals(registeredLocalActor, capturedMainPlayer)) ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !SteamIdCharacterResolver.TryResolve(
                    sender,
                    out SteamIdCharacterHandle senderHandle,
                    out CharacterHandleFailure _) ||
                senderHandle == null || senderHandle.SteamId != sender.m_SteamID ||
                !SteamIdCharacterResolver.TryCapture(
                    senderHandle,
                    out CharacterHandleContinuation senderContinuation,
                    out CharacterHandleFailure _) ||
                senderContinuation == null ||
                !SteamIdCharacterResolver.TryResolve(
                    session.LocalActorSteamId,
                    out SteamIdCharacterHandle localHandle,
                    out CharacterHandleFailure _) ||
                localHandle == null || localHandle.SteamId != session.LocalActorSteamId ||
                !SteamIdCharacterResolver.TryCapture(
                    localHandle,
                    out CharacterHandleContinuation localContinuation,
                    out CharacterHandleFailure _) ||
                localContinuation == null ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    localHandle,
                    out WorldGameObject localActor,
                    out CharacterHandleFailure _) ||
                !ReferenceEquals(localActor, capturedMainPlayer) ||
                !ReferenceEquals(MainGame.me, game) ||
                !ReferenceEquals(MainGame.me?.save, save) ||
                !ReferenceEquals(MainGame.me?.world_root, worldRoot) ||
                !ReferenceEquals(DropsList.me, dropList))
                return false;

            bool authenticatedMember = transport.IsCurrentLobbyMember(sender) &&
                lobby.IsPeerCompatibilityValidated(sender);
            if (localIsHost)
            {
                authenticatedMember = authenticatedMember &&
                    session.LocalActorSteamId == session.HostSteamId &&
                    sender.m_SteamID != session.LocalActorSteamId &&
                    lobby.HasCompletedHostPeerAdmission(sender) &&
                    online.IsRemotePlayer(sender);
            }
            else
            {
                authenticatedMember = authenticatedMember &&
                    sender.m_SteamID == session.HostSteamId &&
                    SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID) == sender;
            }

            if (!InventorySnapshotV2Admission.TryAdmitSender(
                    sender.m_SteamID,
                    session.LocalActorSteamId,
                    session.HostSteamId,
                    localIsHost,
                    authenticatedMember))
                return false;

            // The enrollment is reached only through this exact transport and
            // session; the head read can cross callbacks, so the full lease
            // currentness recheck below runs after the capture. Only an absent
            // enrollment keeps context-only validation; a bound enrollment
            // whose head cannot be authenticated stays typed without a binding
            // and refuses at the sink.
            CampaignOperationBindingStatus campaignStatus =
                ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(
                    transport, session, out CampaignOperationBinding campaignBinding);

            lease = new SnapshotReceiveLease
            {
                Online = online,
                Sync = this,
                Transport = transport,
                Lobby = lobby,
                SubscriptionCycle = subscriptionCycle,
                Session = session,
                LocalActorHandle = localHandle,
                LocalActorContinuation = localContinuation,
                SenderHandle = senderHandle,
                SenderContinuation = senderContinuation,
                Sender = sender,
                Game = game,
                Save = save,
                WorldRoot = worldRoot,
                LocalActor = localActor,
                RegisteredLocalActor = registeredLocalActor,
                DropList = dropList,
                DropObjects = dropObjects,
                CharacterSessionGeneration = characterSessionGeneration,
                LocalIsHost = localIsHost,
                TypedCampaignSession =
                    campaignStatus != CampaignOperationBindingStatus.NoTypedCampaign,
                CampaignBinding =
                    campaignStatus == CampaignOperationBindingStatus.Bound
                        ? campaignBinding
                        : null
            };
            return IsSnapshotReceiveLeaseCurrent(lease);
        }

        private bool IsSnapshotReceiveLeaseCurrent(SnapshotReceiveLease lease)
        {
            if (lease == null)
                return false;
            try
            {
                if (!IsSnapshotReceiveLeasePassiveCurrent(lease) ||
                    !lease.Lobby.IsInLobby ||
                    lease.Lobby.CurrentLobbyID.m_SteamID != lease.Session.LobbyId ||
                    !lease.Transport.IsCurrentLobbyMember(lease.Sender) ||
                    !lease.Lobby.IsPeerCompatibilityValidated(lease.Sender))
                    return false;

                if (lease.LocalIsHost)
                {
                    if (lease.Online.IsHost != true ||
                        lease.Session.LocalActorSteamId != lease.Session.HostSteamId ||
                        !lease.Lobby.HasCompletedHostPeerAdmission(lease.Sender) ||
                        !lease.Online.IsRemotePlayer(lease.Sender))
                        return false;
                }
                else if (lease.Online.IsHost ||
                         lease.Sender.m_SteamID != lease.Session.HostSteamId ||
                         SteamMatchmaking.GetLobbyOwner(lease.Lobby.CurrentLobbyID) != lease.Sender)
                {
                    return false;
                }

                return SteamIdCharacterResolver.TryResolveLocalWorldObject(
                           lease.LocalActorHandle,
                           out WorldGameObject currentActor,
                           out CharacterHandleFailure _) &&
                       currentActor != null &&
                       ReferenceEquals(currentActor, lease.LocalActor) &&
                       IsSnapshotReceiveLeasePassiveCurrent(lease);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // The typed-campaign head of the exact admission. A session with no
        // typed campaign keeps the context-only checks and never reads a head.
        // A typed session whose head cannot be authenticated (Refused at
        // admission, or unreadable/changed now) refuses instead of widening to
        // the context-only path. The head reader may run callbacks, so the
        // passive enrollment check brackets it.
        private static bool IsSnapshotCampaignHeadCurrent(SnapshotReceiveLease lease)
        {
            if (lease == null) return false;
            if (!lease.TypedCampaignSession) return true;
            CampaignOperationBinding binding = lease.CampaignBinding;
            if (binding == null)
                return RefuseCampaignHead("the campaign head was unreadable when the update arrived: " +
                    LastHeadReadRefusalText());
            try
            {
                if (!binding.IsPassiveCurrent())
                    return RefuseCampaignHead("the campaign enrollment changed");
                CampaignRevisionReference observed = binding.ReadCurrentHead();
                if (observed == null)
                    return RefuseCampaignHead("the campaign head became unreadable: " +
                        LastHeadReadRefusalText());
                if (!ReferenceEquals(observed, binding.AdmittedHead))
                    return RefuseCampaignHead("the campaign head moved from r" +
                        binding.AdmittedHead?.Revision + " to r" + observed.Revision);
                if (!binding.IsPassiveCurrent())
                    return RefuseCampaignHead("the campaign enrollment changed");
                lastCampaignHeadRefusal = null;
                return true;
            }
            catch (Exception ex)
            {
                return RefuseCampaignHead("the campaign head check failed: " + ex.Message);
            }
        }

        // Log text only (InventorySync.SnapshotDiagnostics.cs): why the last
        // campaign head check refused, or null when it passed.
        private static string lastCampaignHeadRefusal;

        private static bool RefuseCampaignHead(string reason)
        {
            lastCampaignHeadRefusal = reason;
            return false;
        }

        static partial void DescribeLastHeadReadRefusal(ref string reason);

        private static string LastHeadReadRefusalText()
        {
            string reason = null;
            DescribeLastHeadReadRefusal(ref reason);
            return string.IsNullOrEmpty(reason) ? "no reason recorded" : reason;
        }

        // The passive lease predicate lives with the lease in
        // InventorySync.SnapshotReceiveLease.cs.

        private bool TryReserveSnapshotSequence(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease)
        {
            if (snapshot == null || lease == null || IsStaleSnapshot(snapshot) ||
                !IsSnapshotReceiveLeaseCurrent(lease))
                return false;
            if (snapshot.Sequence == 0U ||
                !snapshotReceiveLane.TryReserve(
                    snapshot.OriginSteamId,
                    snapshot.Sequence,
                    lease.Session.Epoch,
                    out ulong receiveOperation))
                return false;
            lease.ReceiveOperationGeneration = receiveOperation;
            if (IsSnapshotReceiveLeasePassiveCurrent(lease))
                return true;
            snapshotReceiveLane.Release(
                snapshot.OriginSteamId,
                snapshot.Sequence,
                lease.Session.Epoch,
                receiveOperation);
            return false;
        }

        private bool IsSnapshotReceiveOperationPassiveCurrent(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease)
        {
            if (snapshot == null || !IsSnapshotReceiveLeasePassiveCurrent(lease))
                return false;
            return snapshotReceiveLane.IsCurrent(
                       snapshot.OriginSteamId,
                       snapshot.Sequence,
                       lease.Session.Epoch,
                       lease.ReceiveOperationGeneration) &&
                   !HasReceivedSequenceAtLeast(snapshot.OriginSteamId, snapshot.Sequence);
        }

        private bool HasReceivedSequenceAtLeast(ulong originSteamId, uint sequence)
        {
            return lastReceivedSequenceByOrigin.TryGetValue(
                       originSteamId,
                       out uint appliedSequence) &&
                   appliedSequence >= sequence;
        }

        private void ClearSnapshotReceiveSequenceWindows()
        {
            snapshotReceiveLane.Clear();
        }

        private void ReleaseFailedSnapshotReceiveOperation(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease)
        {
            if (snapshot == null || lease == null ||
                lease.ReceiveOperationGeneration == 0UL)
                return;
            snapshotReceiveLane.Release(
                snapshot.OriginSteamId,
                snapshot.Sequence,
                lease.Session.Epoch,
                lease.ReceiveOperationGeneration);
        }

        private bool IsSnapshotReceiveOperationCurrent(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease)
        {
            return IsSnapshotReceiveLeaseCurrent(lease) &&
                   IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease);
        }

        private bool IsSnapshotTargetPassiveCurrent(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            InventoryWgoEntry entry,
            WorldGameObject capturedTarget)
        {
            if (!IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease) ||
                entry == null || capturedTarget == null)
                return false;
            WorldGameObject currentTarget = ResolveWgo(entry);
            return ReferenceEquals(currentTarget, capturedTarget) &&
                   IsAuthorizedReceivedCampaignInventoryTarget(entry, capturedTarget) &&
                   IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease);
        }

        private bool IsSnapshotTargetCurrent(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            InventoryWgoEntry entry,
            WorldGameObject capturedTarget)
        {
            if (!IsSnapshotReceiveOperationCurrent(snapshot, lease) ||
                entry == null || capturedTarget == null)
                return false;
            WorldGameObject currentTarget = ResolveWgo(entry);
            bool sameTarget = ReferenceEquals(currentTarget, capturedTarget) &&
                IsAuthorizedReceivedCampaignInventoryTarget(entry, capturedTarget);
            if (!sameTarget || !IsSnapshotReceiveOperationCurrent(snapshot, lease))
                return false;
            // The active query above can itself invoke callbacks. Resolve and
            // compare the exact target once more afterwards, ending with only
            // passive captured-reference checks.
            return ReferenceEquals(ResolveWgo(entry), capturedTarget) &&
                   IsAuthorizedReceivedCampaignInventoryTarget(entry, capturedTarget) &&
                   IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease);
        }

        // The per-boundary target predicates compare identities only: the
        // target, its data and its two lists. They run at every native Item
        // materialization boundary (twice per decoded node), so none of them
        // walks the target's items. A change to the target's content made while
        // an Item decodes is caught by the first checkpoint of
        // IsSnapshotPreparedTargetContentCurrent, when the entry is prepared.
        private bool IsSnapshotPreparedTargetPassiveCurrent(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            InventoryWgoEntry entry,
            WorldGameObject target,
            SnapshotTargetRegistrationPin targetRegistration,
            Item targetData,
            List<Item> targetInventory,
            List<Item> targetSecondaryInventory,
            bool requireOriginalInventoryState,
            bool campaignChestItemTree = false)
        {
            if (!IsSnapshotTargetPassiveCurrent(snapshot, lease, entry, target) ||
                !IsSnapshotTargetRegistrationEvidenceCurrent(
                    targetRegistration, target) ||
                !ReferenceEquals(target.data, targetData) ||
                campaignChestItemTree &&
                (entry?.UniqueId <= 0L || target.unique_id != entry.UniqueId ||
                 !IsAuthorizedReceivedCampaignInventoryTarget(entry, target) ||
                 !IsNativeCampaignChestItemTreeTarget(target)))
                return false;
            if (requireOriginalInventoryState &&
                (!ReferenceEquals(targetData?.inventory, targetInventory) ||
                 !ReferenceEquals(targetData?.secondary_inventory,
                     targetSecondaryInventory)))
                return false;
            return IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease);
        }

        // The content comparison of a prepared target: the cheap fingerprint
        // captured with the target against a fresh recompute of the live tree,
        // after the same identity checks. It is a real recompute every time,
        // never a cached value, and it runs at exactly two checkpoints per
        // entry. The first ends the entry's preparation, so a native decode
        // that changed the target refuses the whole preparation before any
        // row is installed. The second is the last fence before the sink
        // (ApplyWgoEntry's candidateCurrent slot), after every other reader
        // the apply runs, so no callback can change the tree between the
        // comparison and RestoreSavedInventory.
        // The prepared Item is what RestoreSavedInventory installs. The target
        // fingerprint above proves the destination did not change; this bounded
        // digest proves the admitted source tree's full content, topology,
        // order, expression text/fallback and parameter bag did not change
        // between preparation and the final pre-sink check. It is recomputed,
        // never cached, and is the last content read before the sink. Ordinary
        // capture and polling continue to use BuildCheapItemFingerprint.
        private bool IsSnapshotPreparedItemContentCurrent(PreparedWgoInventory prepared)
        {
            if (prepared == null || prepared.Item == null ||
                prepared.ItemContentDigest == null)
                return false;
            if (!ItemContentDigest.TryCompute(prepared.Item, out byte[] current,
                    out ItemCandidateBindingFailure _))
                return false;
            return SameSnapshotItemContentDigest(
                prepared.ItemContentDigest, current);
        }

        private static bool SameSnapshotItemContentDigest(byte[] expected, byte[] current)
        {
            if (expected == null || current == null || expected.Length != current.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < expected.Length; i++)
                difference |= expected[i] ^ current[i];
            return difference == 0;
        }

        private bool IsSnapshotPreparedTargetContentCurrent(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            InventoryWgoEntry entry,
            PreparedWgoInventory prepared)
        {
            if (prepared == null ||
                !IsSnapshotPreparedTargetPassiveCurrent(
                    snapshot,
                    lease,
                    entry,
                    prepared.Target,
                    prepared.TargetRegistration,
                    prepared.TargetData,
                    prepared.TargetInventory,
                    prepared.TargetSecondaryInventory,
                    requireOriginalInventoryState: true,
                    campaignChestItemTree: prepared.CampaignChestItemTree) ||
                !string.Equals(
                    BuildCheapWgoFingerprint(prepared.Target, false),
                    prepared.TargetFingerprint,
                    StringComparison.Ordinal))
                return false;
            // The fingerprint read may run a test/native callback. Finish with
            // a callback-free target/list/session check so neither a replacement
            // made by that read nor a content change made by a later target
            // resolve can pass as the captured target. This check must not call
            // ResolveWgo: the fingerprint above is the last content read.
            return IsSnapshotPreparedTargetReferencesCurrent(
                       snapshot,
                       lease,
                       entry,
                       prepared.Target,
                       prepared.TargetRegistration,
                       prepared.TargetData,
                       prepared.TargetInventory,
                       prepared.TargetSecondaryInventory,
                       requireOriginalInventoryState: true) &&
                   IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease);
        }

        // Callback-free companion of IsSnapshotPreparedTargetPassiveCurrent.
        // It checks the captured target, its data and its two lists by
        // reference and never resolves the WGO, so no callback can run between
        // the content fingerprint and the caller's mutation.
        private bool IsSnapshotPreparedTargetReferencesCurrent(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            InventoryWgoEntry entry,
            WorldGameObject target,
            SnapshotTargetRegistrationPin targetRegistration,
            Item targetData,
            List<Item> targetInventory,
            List<Item> targetSecondaryInventory,
            bool requireOriginalInventoryState)
        {
            if (!IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease) ||
                entry == null || target == null || target.is_removed ||
                !IsAuthorizedReceivedCampaignInventoryTarget(entry, target) ||
                !IsSnapshotTargetRegistrationEvidenceCurrent(
                    targetRegistration, target) ||
                !ReferenceEquals(target.data, targetData))
                return false;
            if (requireOriginalInventoryState &&
                (!ReferenceEquals(targetData?.inventory, targetInventory) ||
                 !ReferenceEquals(targetData?.secondary_inventory,
                     targetSecondaryInventory)))
                return false;
            return IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease);
        }

        // A prepared selector is not enough to keep authorizing a WGO that was
        // displaced in the shared registry under the same unique ID. Registered
        // targets use the registry's callback-free revision and exact-object
        // fence. Fallback selector eligibility is checked before the final
        // fingerprint; this terminal path uses only a passive map-list snapshot
        // and exact target reference to prove fallback lifetime.
        private static bool IsSnapshotTargetRegistrationEvidenceCurrent(
            SnapshotTargetRegistrationPin pin,
            WorldGameObject target)
        {
            if (pin == null || target == null ||
                !ReferenceEquals(WGORegistry.Instance, pin.Registry) ||
                target.unique_id != pin.UniqueId ||
                !string.Equals(target.obj_id, pin.ObjId, StringComparison.Ordinal) ||
                !string.Equals(target.custom_tag, pin.CustomTag, StringComparison.Ordinal))
                return false;

            if (pin.Registry != null &&
                !pin.Registry.IsCurrentRevision(pin.RegistryRevision))
                return false;
            if (pin.Registered)
                return pin.Registry != null &&
                    pin.Registry.IsCurrentRegistration(target, pin.UniqueId);

            return IsFallbackWorldMapSnapshotCurrent(pin, target);
        }

        private bool TryCaptureSnapshotTargetRegistrationPin(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            InventoryWgoEntry entry,
            WorldGameObject target,
            Func<bool> isCurrent,
            out SnapshotTargetRegistrationPin pin)
        {
            pin = null;
            if (snapshot == null || lease == null || entry == null || target == null ||
                isCurrent == null || !isCurrent())
                return false;

            WGORegistry registry = WGORegistry.Instance;
            long registryRevision = registry?.Revision ?? 0L;
            MainGame game = lease.Game as MainGame;
            List<WorldGameObject> worldMapObjects = WorldMap.objs;
            bool registered = registry != null &&
                registry.IsCurrentRegistration(target, target.unique_id);
            WorldGameObject[] worldMapObjectSnapshot = null;
            if (!registered)
            {
                worldMapObjectSnapshot = CaptureWorldMapObjectReferences(worldMapObjects);
                // Use persistent map-list evidence for map selectors, and the
                // current active-scene copy for nearest-object fallback. Neither
                // check calls the selector resolver again.
                if (worldMapObjectSnapshot == null ||
                    !IsFallbackTargetSelectionCurrent(
                        entry, target, worldMapObjects, game) ||
                    !IsWorldMapObjectReferenceSnapshotCurrent(
                        worldMapObjects, worldMapObjectSnapshot, target))
                    return false;
            }

            if (!isCurrent() || !ReferenceEquals(WGORegistry.Instance, registry) ||
                !ReferenceEquals(WorldMap.objs, worldMapObjects) ||
                (registry != null && !registry.IsCurrentRevision(registryRevision)))
                return false;

            pin = new SnapshotTargetRegistrationPin
            {
                Registry = registry,
                RegistryRevision = registryRevision,
                UniqueId = target.unique_id,
                Registered = registered,
                WorldMapObjects = worldMapObjects,
                WorldMapObjectSnapshot = worldMapObjectSnapshot,
                ObjId = target.obj_id,
                CustomTag = target.custom_tag
            };
            return true;
        }

        private static WorldGameObject[] CaptureWorldMapObjectReferences(
            List<WorldGameObject> worldObjects)
        {
            if (worldObjects == null)
                return null;
            var snapshot = new WorldGameObject[worldObjects.Count];
            for (int i = 0; i < worldObjects.Count; i++)
                snapshot[i] = worldObjects[i];
            return snapshot;
        }

        private static bool IsFallbackWorldMapSnapshotCurrent(
            SnapshotTargetRegistrationPin pin,
            WorldGameObject target)
        {
            return pin != null &&
                IsWorldMapObjectReferenceSnapshotCurrent(
                    pin.WorldMapObjects,
                    pin.WorldMapObjectSnapshot,
                    target) &&
                ReferenceEquals(WorldMap.objs, pin.WorldMapObjects);
        }

        // Callback-free terminal fallback proof: selector eligibility is
        // rechecked before the final content fingerprint. Afterwards compare
        // only the exact captured map-list lifetime/order and target reference.
        private static bool IsWorldMapObjectReferenceSnapshotCurrent(
            List<WorldGameObject> worldObjects,
            WorldGameObject[] snapshot,
            WorldGameObject target)
        {
            if (worldObjects == null || snapshot == null || target == null ||
                worldObjects.Count != snapshot.Length)
                return false;

            bool containsTarget = false;
            for (int i = 0; i < snapshot.Length; i++)
            {
                if (!ReferenceEquals(worldObjects[i], snapshot[i]))
                    return false;
                if (ReferenceEquals(snapshot[i], target))
                    containsTarget = true;
            }
            return containsTarget;
        }

        // Fallback resolution has no registration token. Recompute its selector
        // result from the current native source without resolving: UID lookup
        // includes disabled entries and refuses duplicate ids, tag lookup
        // ignores disabled WGOs, while nearest lookup uses MainGame's active
        // scene copy, distance threshold, and list-order tie break.
        private static bool IsFallbackTargetSelectionCurrent(
            InventoryWgoEntry entry,
            WorldGameObject target,
            List<WorldGameObject> worldObjects,
            MainGame game)
        {
            if (entry == null || target == null)
                return false;

            List<WorldGameObject> activeSceneObjects = null;
            if (entry.UniqueId <= 0L && string.IsNullOrEmpty(entry.CustomTag))
            {
                try
                {
                    activeSceneObjects = game?.GetListOfWorldObjects();
                }
                catch (Exception)
                {
                    return false;
                }
            }

            return IsFallbackTargetSelectionCurrent(
                    entry.UniqueId,
                    entry.ObjId,
                    entry.CustomTag,
                    ToUnityVector3(entry.Position),
                    target,
                    worldObjects,
                    activeSceneObjects);
        }

        private static bool IsFallbackTargetSelectionCurrent(
            long uniqueId,
            string objId,
            string customTag,
            Vector3 position,
            WorldGameObject target,
            List<WorldGameObject> worldObjects,
            List<WorldGameObject> activeSceneObjects)
        {
            try
            {
                if (target == null || worldObjects == null)
                    return false;

                if (uniqueId > 0L)
                {
                    int matches = 0;
                    for (int i = 0; i < worldObjects.Count; i++)
                    {
                        WorldGameObject candidate = worldObjects[i];
                        if (candidate == null || candidate.unique_id != uniqueId)
                            continue;
                        matches++;
                        if (!ReferenceEquals(candidate, target))
                            return false;
                    }
                    return matches == 1;
                }

                if (!string.IsNullOrEmpty(customTag))
                {
                    int matches = 0;
                    for (int i = 0; i < worldObjects.Count; i++)
                    {
                        WorldGameObject candidate = worldObjects[i];
                        if (candidate == null || candidate.IsDisabled() || !string.Equals(
                                candidate.custom_tag, customTag, StringComparison.Ordinal))
                            continue;
                        matches++;
                        if (!ReferenceEquals(candidate, target))
                            return false;
                    }
                    return matches == 1;
                }

                if (string.IsNullOrEmpty(objId) || activeSceneObjects == null)
                    return false;
                float nearestSqr = 128f * 128f;
                WorldGameObject nearest = null;
                for (int i = 0; i < activeSceneObjects.Count; i++)
                {
                    WorldGameObject candidate = activeSceneObjects[i];
                    if (candidate == null || !string.Equals(
                            candidate.obj_id, objId, StringComparison.Ordinal) ||
                        candidate.GetComponent<RemoteBuildingPreviewMarker>() != null)
                        continue;

                    Vector3 candidatePosition = candidate.transform.position;
                    float dx = candidatePosition.x - position.x;
                    float dy = candidatePosition.y - position.y;
                    float dz = candidatePosition.z - position.z;
                    float distance = dx * dx + dy * dy + dz * dz;
                    if (distance < nearestSqr)
                    {
                        nearestSqr = distance;
                        nearest = candidate;
                    }
                }
                return ReferenceEquals(nearest, target);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool IsSnapshotPreparedTargetCurrent(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            InventoryWgoEntry entry,
            PreparedWgoInventory prepared,
            bool requireOriginalInventoryState)
        {
            if (prepared == null ||
                !IsSnapshotTargetCurrent(snapshot, lease, entry, prepared.Target) ||
                !IsSnapshotTargetRegistrationEvidenceCurrent(
                    prepared.TargetRegistration, prepared.Target) ||
                prepared.CampaignChestItemTree &&
                (entry?.UniqueId <= 0L ||
                 prepared.Target.unique_id != entry.UniqueId ||
                 !IsAuthorizedReceivedCampaignInventoryTarget(
                     entry, prepared.Target) ||
                 !IsNativeCampaignChestItemTreeTarget(prepared.Target)))
                return false;
            if (requireOriginalInventoryState &&
                (!ReferenceEquals(prepared.Target.data, prepared.TargetData) ||
                 !ReferenceEquals(prepared.TargetData?.inventory,
                    prepared.TargetInventory) ||
                 !ReferenceEquals(prepared.TargetData?.secondary_inventory,
                     prepared.TargetSecondaryInventory)))
                return false;
            if (!requireOriginalInventoryState &&
                !ReferenceEquals(prepared.Target.data, prepared.Item))
                return false;
            return IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease);
        }

        // Why the last refused snapshot's item trees were refused (log only).
        private string lastItemTreeRefusal;

        // Log only (InventorySync.SnapshotDiagnostics.cs): a live snapshot
        // that passed validation but was not installed, and the step it
        // stopped at.
        partial void NoteLiveSnapshotNotInstalled(InventorySnapshot snapshot, string stage);

        // Why the last live snapshot preparation stopped (log only).
        private string snapshotPrepareRefusal;

        private bool TryValidateSnapshotItemTrees(InventorySnapshot snapshot)
        {
            lastItemTreeRefusal = null;
            if (snapshot == null)
                return false;
            string refusal = null;
            bool valid = InventorySnapshotV2ReceiveFlow.TryValidateSerializedItems(
                snapshot,
                (entry, rootSecondaryCarried, json) =>
                {
                    // Ordinary campaign documents retain their existing fast
                    // path. Only a marked chest tree resolves a native target.
                    if (!IsCampaignChestItemTreeDocument(json))
                    {
                        string itemReason = null;
                        return BoundedItemJson.TryValidate(
                                json, ItemOwnershipContext.CampaignWorldState,
                                out itemReason) ||
                            NoteItemTreeRefusal(ref refusal, DescribeItemTreeRefusal(
                                entry, rootSecondaryCarried, itemReason, json));
                    }

                    // The marker is a dedicated route: bind it to the exact
                    // positive UID carried on the wire, an authorized row key,
                    // and the registered native Chest before parsing the tree.
                    if (entry == null || entry.UniqueId <= 0L)
                    {
                        refusal = refusal ?? DescribeItemTreeRefusal(
                            entry, rootSecondaryCarried, "chest tree without a unique ID", json);
                        return false;
                    }
                    WorldGameObject target = ResolveWgo(entry);
                    string chestReason = null;
                    if (target == null || target.unique_id != entry.UniqueId ||
                        !IsAuthorizedReceivedCampaignInventoryTarget(entry, target) ||
                        !IsNativeCampaignChestItemTreeTarget(target) ||
                        !TryValidateCampaignChestItemTree(json,
                            rootSecondaryCarried, out ItemProducerClaim _,
                            out chestReason))
                    {
                        refusal = refusal ?? DescribeItemTreeRefusal(
                            entry, rootSecondaryCarried,
                            "chest tree: " + (chestReason ?? (target == null
                                ? "target not found"
                                : "target not authorized or not a chest")), json);
                        return false;
                    }
                    return target.unique_id == entry.UniqueId &&
                        IsAuthorizedReceivedCampaignInventoryTarget(entry, target) &&
                        IsNativeCampaignChestItemTreeTarget(target) &&
                        ReferenceEquals(ResolveWgo(entry), target);
                },
                json =>
                {
                    if (BoundedItemJson.TryValidate(
                            json, ItemOwnershipContext.CampaignWorldState,
                            out string dropReason))
                        return true;
                    refusal = refusal ?? "drop item: " + dropReason + " " + ShortItemJson(json);
                    return false;
                });
            if (!valid)
                lastItemTreeRefusal = refusal;
            return valid;
        }

        // Keeps the first refusal reason; always false, so it ends a failed validation.
        private static bool NoteItemTreeRefusal(ref string refusal, string reason)
        {
            refusal = refusal ?? reason;
            return false;
        }

        private static string DescribeItemTreeRefusal(
            InventoryWgoEntry entry, bool rootSecondaryCarried, string reason, string json)
        {
            string row = entry == null
                ? "row=<none>"
                : "row key='" + entry.Key + "' obj='" + (entry.ObjId ?? string.Empty) + "'";
            return row + (rootSecondaryCarried ? " (root item)" : " (secondary item)") +
                ": " + (string.IsNullOrEmpty(reason) ? "no reason" : reason) + " " +
                ShortItemJson(json);
        }

        private static string ShortItemJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return "json=<empty>";
            return "json=" + (json.Length <= 240 ? json : json.Substring(0, 240) + "...");
        }

        private bool TryDeserializeSnapshotItem(
            string json,
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            InventoryWgoEntry entry,
            WorldGameObject target,
            Func<bool> targetIsCurrentPassive,
            bool campaignChestItemTree,
            bool campaignChestRoot,
            out Item item)
        {
            Func<bool> passiveCurrent = targetIsCurrentPassive ??
                (entry == null
                    ? (Func<bool>)(() => IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease))
                    : () => IsSnapshotTargetPassiveCurrent(snapshot, lease, entry, target));
            bool CampaignChestCurrent() => campaignChestItemTree &&
                entry != null && target != null && entry.UniqueId > 0L &&
                target.unique_id == entry.UniqueId && passiveCurrent() &&
                IsAuthorizedReceivedCampaignInventoryTarget(entry, target) &&
                IsNativeCampaignChestItemTreeTarget(target, passiveCurrent) &&
                passiveCurrent();
            return InventorySnapshotV2ReceiveFlow.TryRead(
                passiveCurrent,
                () =>
                {
                    if (!campaignChestItemTree ||
                        !IsCampaignChestItemTreeDocument(json))
                        return DeserializeItemGuarded(json, passiveCurrent);
                    if (!CampaignChestCurrent())
                        throw new InvalidDataException(
                            "campaign chest target changed before nested Item decode");
                    if (!TryDeserializeCampaignChestItemTree(
                            json, rootSecondaryCarried: campaignChestRoot,
                            emptyCreatesDefaultItem: true, CampaignChestCurrent,
                            out Item chestItem, out ItemProducerClaim _,
                            out string chestError))
                        throw new InvalidDataException(chestError);
                    if (!CampaignChestCurrent())
                        throw new InvalidDataException(
                            "campaign chest target changed during nested Item decode");
                    return chestItem;
                },
                out item);
        }

        private bool TryPrepareSnapshotItems(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            Func<bool> isCurrent,
            bool requireExactTargets,
            out PreparedSnapshotItems prepared)
        {
            prepared = null;
            snapshotPrepareRefusal = null;
            if (snapshot == null || isCurrent == null || !isCurrent())
                return false;

            var candidate = new PreparedSnapshotItems();
            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
            {
                if (!isCurrent())
                    return false;
                InventoryWgoEntry entry = snapshot.WgoEntries[i];
                if (entry == null)
                    return false;
                if (entry.IsLocalPlayerInventory)
                {
                    if (requireExactTargets) return false;
                    continue;
                }

                WorldGameObject target = ResolveWgo(entry);
                if (!isCurrent())
                    return false;
                // Preserve the legacy no-mutation behavior for a campaign WGO
                // that is not yet present in this client's world. Resolved
                // targets still require exact identity and ownership below;
                // an unresolved row is omitted from prepared/applied baselines
                // and may be sent again by a later snapshot.
                if (target == null)
                {
                    if (requireExactTargets) return false;
                    continue;
                }
                if (!IsAuthorizedReceivedCampaignInventoryTarget(entry, target))
                {
                    snapshotPrepareRefusal = "target not authorized: " + entry.ObjId;
                    return false;
                }
                // Ordinary shared campaign chests are host-owned. Guests may
                // submit other campaign WGO proposals in the same snapshot,
                // but a chest row is never an authority to overwrite the
                // host's chest contents. Refuse that row before native Item
                // deserialization; the host's V3 chest result remains the
                // only client-originated chest mutation route.
                if (lease?.LocalIsHost == true &&
                    snapshot.OriginSteamId != lease.Session.HostSteamId)
                {
                    OrdinaryChestTargetClassification chestClassification =
                        ClassifyHostOwnedOrdinaryCampaignChestTarget(
                            target, isCurrent,
                            out NativeWgoIdResolver.Binding chestTargetBinding);
                    if (!isCurrent() ||
                        chestClassification ==
                            OrdinaryChestTargetClassification.Uncertain)
                        return false;
                    if (chestClassification ==
                        OrdinaryChestTargetClassification.HostOwnedOrdinaryChest)
                    {
                        if (!isCurrent() ||
                            !NativeWgoIdResolver.IsCurrentTarget(
                                chestTargetBinding, target) ||
                            !isCurrent())
                            return false;
                        continue;
                    }
                }
                bool campaignChestItemTree =
                    IsCampaignChestItemTreeDocument(entry.ItemJson);
                List<string> receivedSecondary = entry.SecondaryItemJsons;
                for (int j = 0; !campaignChestItemTree &&
                        receivedSecondary != null && j < receivedSecondary.Count; j++)
                    campaignChestItemTree =
                        IsCampaignChestItemTreeDocument(receivedSecondary[j]);
                if (campaignChestItemTree &&
                    (entry.UniqueId <= 0L ||
                     target.unique_id != entry.UniqueId ||
                     !IsAuthorizedReceivedCampaignInventoryTarget(entry, target) ||
                     !IsNativeCampaignChestItemTreeTarget(target, isCurrent)))
                    return false;
                if (!isCurrent()) return false;
                if (QuestSideEffectSync.IsHostOwnedStarterContainer(target) ||
                    CraftSync.Instance?.ShouldPreserveAutopsyInventory(target) == true)
                {
                    if (requireExactTargets) return false;
                    continue;
                }
                if (requireExactTargets &&
                    !IsReceiverBaselineEligibleWgo(target, isCurrent))
                    return false;
                Item targetData = target.data;
                List<Item> targetInventory = targetData?.inventory;
                List<Item> targetSecondaryInventory = targetData?.secondary_inventory;
                if (!TryCaptureSnapshotTargetRegistrationPin(
                        snapshot, lease, entry, target, isCurrent,
                        out SnapshotTargetRegistrationPin targetRegistration) ||
                    !isCurrent())
                {
                    snapshotPrepareRefusal = "target registration not pinned: " + entry.ObjId;
                    return false;
                }
                // One capture of the target's content per entry. Everything
                // below reuses this text: the per-boundary predicates compare
                // identities only, and the content is recomputed at the two
                // checkpoints of IsSnapshotPreparedTargetContentCurrent.
                string targetFingerprint = BuildCheapWgoFingerprint(target, false);
                Func<bool> targetPassiveCurrent = () =>
                    IsSnapshotPreparedTargetPassiveCurrent(
                        snapshot,
                        lease,
                        entry,
                        target,
                        targetRegistration,
                        targetData,
                        targetInventory,
                        targetSecondaryInventory,
                        requireOriginalInventoryState: true,
                        campaignChestItemTree: campaignChestItemTree);
                var preparedEntry = new PreparedWgoInventory
                {
                    Entry = entry,
                    Target = target,
                    TargetRegistration = targetRegistration,
                    TargetData = targetData,
                    TargetInventory = targetInventory,
                    TargetSecondaryInventory = targetSecondaryInventory,
                    TargetFingerprint = targetFingerprint,
                    CampaignChestItemTree = campaignChestItemTree
                };
                if (!IsSnapshotPreparedTargetCurrent(
                        snapshot,
                        lease,
                        entry,
                        preparedEntry,
                        requireOriginalInventoryState: true) ||
                    !TryDeserializeSnapshotItem(
                        entry.ItemJson,
                        snapshot,
                        lease,
                        entry,
                        target,
                        targetPassiveCurrent,
                        campaignChestItemTree,
                        campaignChestRoot: true,
                        out Item item) ||
                    !IsSnapshotPreparedTargetCurrent(
                        snapshot,
                        lease,
                        entry,
                        preparedEntry,
                        requireOriginalInventoryState: true))
                {
                    snapshotPrepareRefusal = "item not read or target changed: " + entry.ObjId;
                    return false;
                }

                var secondary = new List<Item>(entry.SecondaryItemJsons.Count);
                for (int j = 0; j < entry.SecondaryItemJsons.Count; j++)
                {
                    if (!targetPassiveCurrent() ||
                        !TryDeserializeSnapshotItem(
                            entry.SecondaryItemJsons[j],
                            snapshot,
                            lease,
                            entry,
                            target,
                            targetPassiveCurrent,
                            campaignChestItemTree,
                            campaignChestRoot: false,
                            out Item secondaryItem) ||
                        !targetPassiveCurrent())
                        return false;
                    if (secondaryItem == null)
                        return false;
                    secondary.Add(secondaryItem);
                }

                // Checkpoint one: the native decodes above can run callbacks, so
                // the target's content is recomputed once, here, before this
                // entry's preparation succeeds.
                if (item == null || !IsSnapshotPreparedTargetCurrent(
                        snapshot,
                        lease,
                        entry,
                        preparedEntry,
                        requireOriginalInventoryState: true) ||
                    !IsSnapshotPreparedTargetContentCurrent(
                        snapshot,
                        lease,
                        entry,
                        preparedEntry))
                {
                    snapshotPrepareRefusal = "target content changed while preparing: " + entry.ObjId;
                    return false;
                }
                // The row's fingerprint is taken from the exact Item that is
                // installed, after its secondary list is attached, so the
                // baseline published for the row describes what is installed.
                item.secondary_inventory = secondary;
                entry.Fingerprint = BuildCheapItemFingerprint(item);
                if (!ItemContentDigest.TryCompute(item,
                        out preparedEntry.ItemContentDigest,
                        out ItemCandidateBindingFailure digestFailure))
                {
                    snapshotPrepareRefusal = "item digest refused (" + digestFailure + "): " + entry.ObjId;
                    return false;
                }
                // Worker custody of a typed session is observed, never
                // enforced: the entry joins the prepared rows whatever the
                // answer, on every receiver and in every mode. It is judged on
                // the finished tree the digest above describes. The resolver
                // reads the live worker registry (no head read); the loop's
                // operation check and the sink's own target and content fences
                // follow it.
                ObserveSnapshotEntryWorkerCustody(
                    lease,
                    entry,
                    item,
                    requireExactTargets,
                    candidate.WorkerCustodyObservations);
                preparedEntry.Item = item;
                candidate.Wgo.Add(entry, preparedEntry);
            }

            if (snapshot.HasDrops)
            {
                for (int i = 0; i < snapshot.Drops.Count; i++)
                {
                    if (!IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease))
                        return false;
                    InventoryDropEntry entry = snapshot.Drops[i];
                    if (entry == null ||
                        !TryDeserializeSnapshotItem(
                            entry.ItemJson,
                            snapshot,
                            lease,
                            null,
                            null,
                            null,
                            campaignChestItemTree: false,
                            campaignChestRoot: false,
                            out Item item) ||
                        !IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease))
                        return false;
                    // Empty roots are valid containers in WGO records, but an
                    // empty campaign drop is not installable. Refuse it during
                    // preparation so no earlier WGO row is applied first.
                    if (item == null || item.IsEmpty() ||
                        !IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease))
                        return false;
                    candidate.Drops.Add(item);
                }
            }

            if (!isCurrent())
                return false;
            prepared = candidate;
            return true;
        }

        private Dictionary<string, string> CapturePendingClientBaselines(
            ISet<string> pendingKeys,
            Func<bool> isCurrent)
        {
            if (pendingKeys == null || isCurrent == null || !isCurrent())
                return null;
            var captured = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string key in pendingKeys)
            {
                if (hostBaselineWgoFingerprints.TryGetValue(
                        key,
                        out string fingerprint))
                    captured[key] = fingerprint;
            }
            return isCurrent() ? captured : null;
        }

        private bool TryBuildLastSentFingerprint(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            out string fingerprint)
        {
            fingerprint = null;
            Func<bool> isCurrent = () =>
                IsSnapshotReceiveOperationCurrent(snapshot, lease);
            Func<bool> isPassiveCurrent = () =>
                IsSnapshotReceiveOperationPassiveCurrent(snapshot, lease);
            if (!isCurrent())
                return false;

            List<WgoCheapFingerprint> cheapFingerprints;
            try
            {
                cheapFingerprints = CaptureCheapWgoFingerprints(isPassiveCurrent);
            }
            catch (Exception)
            {
                return false;
            }
            if (!isCurrent())
                return false;

            var builder = new StringBuilder(cheapFingerprints.Count * 48);
            for (int i = 0; i < cheapFingerprints.Count; i++)
            {
                if (!isPassiveCurrent())
                    return false;
                WgoCheapFingerprint entry = cheapFingerprints[i];
                builder.Append(entry.Key).Append('=').Append(entry.Fingerprint).Append('\n');
            }
            if (!isCurrent())
                return false;

            string publishedDropsFingerprint = snapshot.HasDrops
                ? snapshot.DropsFingerprint
                : hostBaselineDropsFingerprint;
            fingerprint = false + "\nTB:\nWGO:\n" + builder +
                          "\nDROPS:" + publishedDropsFingerprint;
            return isCurrent();
        }
    }
}
