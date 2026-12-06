using System;
using System.Threading;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        // The exact solo-host projection. Non-null only while one admitted
        // solo startup owns the published host/own-player projection. It never
        // enables online co-op or creates a remote peer record.
        private object soloHostProjectionClaim;
        private PlayerComponent soloHostProjectionPlayer;

        /// <summary>
        /// Publishes the host projection of one explicitly admitted solo-host
        /// startup: this exact local component becomes the host's own player
        /// while online co-op stays disabled because the lobby has no peer.
        /// The guarded claim keeps the transition atomic with the startup
        /// phase machine and is released as soon as the promotion returns.
        /// </summary>
        internal bool EnableSoloHostProjectionForNativeStartup(
            PlayerComponent exactLocalPlayer, object operationClaim,
            Func<bool> isCurrent)
        {
            if (exactLocalPlayer == null || operationClaim == null ||
                isCurrent == null)
                return false;
            if (Interlocked.CompareExchange(ref soloHostProjectionClaim,
                    operationClaim, null) != null)
                return false;

            if (!CanPublishSoloHostProjection())
            {
                ReleaseSoloHostProjectionClaim(operationClaim);
                return false;
            }

            // isCurrent is caller code and can re-enter teardown or publish a
            // successor. Revalidate both authority and this exact claim after it
            // returns, before writing any host fields.
            if (!IsSoloHostProjectionCurrent(operationClaim, isCurrent) ||
                !CanPublishSoloHostProjection())
            {
                ReleaseSoloHostProjectionClaim(operationClaim);
                return false;
            }

            IsHost = true;
            sessionHostKey = default(PeerSessionKey);
            localPlayer = exactLocalPlayer;
            soloHostProjectionPlayer = exactLocalPlayer;
            if (!IsSoloHostProjectionCurrent(operationClaim, isCurrent) ||
                !ReferenceEquals(localPlayer, exactLocalPlayer) ||
                !ReferenceEquals(soloHostProjectionPlayer, exactLocalPlayer))
            {
                ClearSoloHostProjection(operationClaim);
                return false;
            }
            return true;
        }

        /// <summary>
        /// True while the exact solo-host projection stands committed: the host fields
        /// are set, online co-op is not enabled, the projection's own component is still
        /// the local player, and its startup claim has been released (the startup receipt
        /// committed). Passive: no Steam or native query.
        /// </summary>
        internal bool IsSoloHostProjectionActive =>
            !IsOnlineCoopEnabled && IsHost && soloHostProjectionPlayer != null &&
            ReferenceEquals(localPlayer, soloHostProjectionPlayer) &&
            Volatile.Read(ref soloHostProjectionClaim) == null;

        private bool CanPublishSoloHostProjection() =>
            !IsOnlineCoopEnabled && !IsHost && localPlayer == null &&
            soloHostProjectionPlayer == null;

        private bool IsSoloHostProjectionCurrent(object operationClaim,
            Func<bool> isCurrent)
        {
            if (!ReferenceEquals(Volatile.Read(ref soloHostProjectionClaim),
                    operationClaim))
                return false;
            bool current;
            try { current = isCurrent(); }
            catch (Exception) { return false; }
            return current && ReferenceEquals(
                Volatile.Read(ref soloHostProjectionClaim), operationClaim);
        }

        /// <summary>
        /// Releases only the guarded claim after the exact startup receipt has
        /// committed. The published host/own-player fields remain until teardown
        /// so a later running join can use the ordinary host-enable path.
        /// </summary>
        internal void ReleaseSoloHostProjectionClaim(object operationClaim)
        {
            if (operationClaim != null)
                Interlocked.CompareExchange(ref soloHostProjectionClaim, null,
                    operationClaim);
        }

        /// <summary>
        /// Clears only this exact solo projection, keeping any other manager
        /// state untouched.
        /// </summary>
        internal bool ClearSoloHostProjection(object operationClaim)
        {
            if (operationClaim == null ||
                !ReferenceEquals(Volatile.Read(ref soloHostProjectionClaim),
                    operationClaim))
                return false;
            ClearSoloHostProjectionFields(operationClaim);
            return true;
        }

        /// <summary>
        /// Menu return, lobby leave, or refusal teardown for a solo projection.
        /// A real online session keeps its own teardown path unchanged.
        /// </summary>
        internal void ClearSoloHostProjectionOnTeardown()
        {
            object claim = Volatile.Read(ref soloHostProjectionClaim);
            if (claim != null)
            {
                ClearSoloHostProjectionFields(claim);
                return;
            }
            PlayerComponent projected = soloHostProjectionPlayer;
            if (projected == null)
                return;
            soloHostProjectionPlayer = null;
            if (!IsOnlineCoopEnabled && IsHost &&
                ReferenceEquals(localPlayer, projected))
            {
                localPlayer = null;
                IsHost = false;
                sessionHostKey = default(PeerSessionKey);
            }
        }

        private void ClearSoloHostProjectionFields(object operationClaim)
        {
            PlayerComponent projected = soloHostProjectionPlayer;
            if (Interlocked.CompareExchange(ref soloHostProjectionClaim, null,
                    operationClaim) != operationClaim)
                return;
            soloHostProjectionPlayer = null;
            if (!IsOnlineCoopEnabled && IsHost &&
                ReferenceEquals(localPlayer, projected))
            {
                localPlayer = null;
                IsHost = false;
                sessionHostKey = default(PeerSessionKey);
            }
        }
        /// <summary>
        /// Enable online co-op as the HOST for one authenticated lobby peer.
        /// </summary>
        public bool EnableAsHost(CSteamID clientSteamID) =>
            nativeStartupHostActivationClaim != null
                ? false
                : EnableAsHostCore(clientSteamID, null, null, null, null, null);

        /// <summary>
        /// Enable the host for an exact accepted running join. The callback binds campaign records after host
        /// authority is online, but before any live sync lane or secondary-peer state can be published.
        /// </summary>
        internal bool EnableAsHostForRunningGameJoin(CSteamID clientSteamID,
            Func<bool> prepareCampaignRecordsBeforeReplication)
        {
            if (clientSteamID == CSteamID.Nil || prepareCampaignRecordsBeforeReplication == null ||
                nativeStartupHostActivationClaim != null)
                return false;
            return EnableAsHostCore(clientSteamID, null, null, null, null,
                prepareCampaignRecordsBeforeReplication);
        }

        internal bool EnableAsHostForNativeStartup(CSteamID clientSteamID,
            PlayerComponent exactLocalPlayer, object operationClaim,
            Func<bool> isCurrent, Func<bool> enterHostInProgress)
        {
            if (exactLocalPlayer == null || operationClaim == null ||
                isCurrent == null || enterHostInProgress == null)
                return false;
            return EnableAsHostCore(clientSteamID, exactLocalPlayer,
                operationClaim, isCurrent, enterHostInProgress, null);
        }

        private bool EnableAsHostCore(CSteamID clientSteamID,
            PlayerComponent exactLocalPlayer, object operationClaim,
            Func<bool> isCurrent, Func<bool> enterHostInProgress,
            Func<bool> prepareCampaignRecordsBeforeReplication)
        {
            bool guarded = operationClaim != null;
            // A committed solo startup keeps its own host/player projection so
            // the local host remains enrolled while a later running join is
            // attempted. Snapshot that exact projection before this ordinary
            // activation writes any host state; a failed peer admission must
            // clean only the attempted peer and leave the existing own actor
            // available for enrollment and retry.
            PlayerComponent existingSoloProjection = !guarded &&
                !IsOnlineCoopEnabled && IsHost && localPlayer != null &&
                ReferenceEquals(soloHostProjectionPlayer, localPlayer)
                    ? localPlayer
                    : null;
            bool hasExactSoloProjection() => existingSoloProjection != null &&
                IsHost && ReferenceEquals(localPlayer, existingSoloProjection) &&
                ReferenceEquals(soloHostProjectionPlayer,
                    existingSoloProjection);
            bool current() => !guarded ||
                ReferenceEquals(nativeStartupHostActivationClaim, operationClaim) &&
                isCurrent();
            bool startupStep(Action step)
            {
                if (guarded && !current()) return false;
                step();
                return !guarded || current();
            }
            bool hostStatePublished = false;
            bool activationPendingCompletion = false;
            bool failed(SecondaryRemotePeer exactPeer = null,
                PlayerComponent exactLocal = null)
            {
                if (guarded &&
                    ReferenceEquals(nativeStartupHostActivationClaim,
                        operationClaim))
                {
                    try
                    {
                        RollbackNativeStartupHostSecondaryRecords(
                            operationClaim);
                    }
                    catch (Exception)
                    {
                        // Keep the originating activation failure intact.
                    }
                    if (!ReferenceEquals(nativeStartupHostActivationClaim,
                            operationClaim))
                        return false;
                    if (exactPeer != null)
                    {
                        try
                        {
                            remotePeerRecords?.Release(exactPeer.Key, exactPeer,
                                PeerRecordReleaseReason.Cancelled);
                        }
                        catch (Exception)
                        {
                            // Keep the activation failure/result intact.
                        }
                    }
                    if (ReferenceEquals(nativeStartupHostActivationClaim,
                            operationClaim) &&
                        hostStatePublished &&
                        IsHost && ReferenceEquals(localPlayer, exactLocal))
                    {
                        IsOnlineCoopEnabled = false;
                        localPlayer = null;
                        IsHost = false;
                    }
                    Interlocked.CompareExchange(
                        ref nativeStartupHostActivationClaim, null,
                        operationClaim);
                }
                else if (!guarded)
                {
                    if (exactPeer != null)
                    {
                        remotePeerRecords?.Release(exactPeer.Key, exactPeer,
                            PeerRecordReleaseReason.Cancelled);
                        remotePeerRecords?.ClearSelection();
                    }
                    if (hostStatePublished && IsHost &&
                        ReferenceEquals(localPlayer, exactLocal))
                    {
                        IsOnlineCoopEnabled = false;
                        if (!hasExactSoloProjection())
                        {
                            localPlayer = null;
                            IsHost = false;
                        }
                    }
                }
                return false;
            }

            if (guarded && Interlocked.CompareExchange(
                    ref nativeStartupHostActivationClaim, operationClaim, null) != null)
                return false;

            SecondaryRemotePeer hostClient = null;
            try
            {
            if (guarded && !current()) return failed();

            // Enable runs only after a native player/save exists. A lobby may be
            // created earlier; that is not an online-world admission yet.
            if (!CampaignSaveFieldBoundary.EnsureCoverage(MainGame.me?.save))
            {
                CoopMod.Logger.LogError("[OnlineCoopManager] Host enable refused: campaign save fields are unavailable or unclassified");
                return failed();
            }
            if (guarded && !current()) return failed();
            if (IsOnlineCoopEnabled)
            {
                CoopMod.Logger.LogWarning("[OnlineCoopManager] Online co-op already enabled!");
                return guarded ? failed() : true;
            }

            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure localFailure))
            {
                CoopMod.Logger.LogError(
                    "[CharacterHandle] Refused host enable: local actor " +
                    $"resolution failed ({localFailure})");
                return failed();
            }
            if (!SteamIdCharacterResolver.TryResolve(clientSteamID,
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure remoteFailure))
            {
                CoopMod.Logger.LogError(
                    "[CharacterHandle] Refused host enable: remote actor " +
                    $"was not admitted by the lobby boundary ({remoteFailure})");
                return failed();
            }
            if (guarded && !current()) return failed();
            if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle _,
                    out WorldGameObject localWorldObject,
                    out CharacterHandleFailure worldPlayerFailure))
            {
                CoopMod.Logger.LogError(
                    "[OnlineCoopManager] Cannot enable online co-op - local " +
                    $"character is unavailable ({worldPlayerFailure})");
                return failed();
            }
            if (guarded && !current()) return failed();
            PlayerComponent resolvedLocalPlayer =
                localWorldObject.GetComponent<PlayerComponent>();
            if (resolvedLocalPlayer == null || guarded &&
                !ReferenceEquals(resolvedLocalPlayer, exactLocalPlayer))
            {
                CoopMod.Logger.LogError(
                    "[OnlineCoopManager] Cannot enable online co-op - local " +
                    "player component is unavailable");
                return failed();
            }
            CoopMod.Logger.LogInfo("[OnlineCoopManager] Enabling online co-op as HOST...");
            if (guarded && !current())
                return failed(null, exactLocalPlayer);
            // Keep callback-capable diagnostics in the claimed-but-unpublished
            // phase. The phase CAS and exact host projection are synchronous:
            // once HostInProgress is visible, publish IsHost and this exact
            // component before any further currentness check or callback.
            if (guarded && !enterHostInProgress())
                return failed(null, exactLocalPlayer);
            IsHost = true;
            sessionHostKey = default(PeerSessionKey);
            localPlayer = resolvedLocalPlayer;
            hostStatePublished = true;
            if (guarded && !current())
                return failed(null, exactLocalPlayer);
            if (!TryEnsureRemotePeerRecord(
                    clientSteamID,
                    "host enable",
                    out hostClient))
            {
                return failed(null,
                    exactLocalPlayer ?? resolvedLocalPlayer);
            }
            if (guarded && !current())
                return failed(hostClient, exactLocalPlayer);
            remotePeerRecords.Select(hostClient.Key);
            remotePlayerMissingFromLobby = false;
            lastLobbyCheckTime = Time.realtimeSinceStartup;
            ResetPositionSyncState();
            CoopMod.Logger.LogInfo($"[OnlineCoopManager] Found local player: {localPlayer.gameObject.name}");
            if (guarded && !current())
                return failed(hostClient, exactLocalPlayer);

            SessionActorOverheadProjections.Clear();
            if (guarded && !current())
                return failed(hostClient, exactLocalPlayer);
            SpawnRemotePlayer();
            // Native remote-player construction can re-enter into a new actor,
            // session, attempt, or manager. Revalidate before this old call may
            // promote the manager's online flag or initialize any sync systems.
            if (guarded && !current())
                return failed(hostClient, exactLocalPlayer);
            if (hostClient.Player == null || !hostClient.SpawnComplete)
            {
                if (guarded)
                    return failed(hostClient, exactLocalPlayer);
                return failed(hostClient,
                    exactLocalPlayer ?? resolvedLocalPlayer);
            }
            IsOnlineCoopEnabled = true;
            if (guarded && !current())
                return failed(hostClient, exactLocalPlayer);
            if (prepareCampaignRecordsBeforeReplication != null &&
                (!prepareCampaignRecordsBeforeReplication() ||
                 !ReferenceEquals(OnlineCoopManager.Instance, this) ||
                 !IsOnlineCoopEnabled || !IsHost || !MainGame.game_started))
                return failed(hostClient,
                    exactLocalPlayer ?? resolvedLocalPlayer);
            if (guarded)
            {
                PeerAvatarRecordStore<SecondaryRemotePeer> capturedStore =
                    remotePeerRecords;
                NativeStartupHostSecondaryRecordJournal<SecondaryRemotePeer>
                    previousJournal = nativeStartupHostSecondaryRecordJournal;
                if (!current() || capturedStore == null ||
                    previousJournal != null && ReferenceEquals(
                        previousJournal.OwnerClaim, operationClaim))
                    return failed(hostClient, exactLocalPlayer);

                nativeStartupHostSecondaryRecordJournal =
                    new NativeStartupHostSecondaryRecordJournal<SecondaryRemotePeer>(
                        operationClaim, capturedStore);
                if (!current() || !ReferenceEquals(capturedStore,
                        remotePeerRecords) || !ReferenceEquals(
                        nativeStartupHostSecondaryRecordJournal.OwnerClaim,
                        operationClaim))
                    return failed(hostClient, exactLocalPlayer);
            }
            EnableSecondaryRemotePeers();
            if (guarded && !current())
                return failed(hostClient, exactLocalPlayer);

            // Enable time synchronization (host broadcasts time)
            if (!startupStep(() => GameTimeSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            // Enable weather synchronization (host broadcasts selected weather timeline)
            if (!startupStep(() => WeatherSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            // Enable full player stat/buff/action parity synchronization
            if (!startupStep(() => PlayerParitySync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            // Enable player sprite/child-transform visual delta synchronization
            if (!startupStep(() => PlayerVisualSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            // Enable host-driven NPC visual synchronization
            if (!startupStep(() => NpcVisualSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            // Enable live inventory/item/drop synchronization
            if (!startupStep(() => InventorySync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => WGODestructionSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => WGOStateSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => LiveWGOTransformSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => HostAuthorityInteractionSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => CraftSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => WorkIndicatorSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => TechSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => QuestSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => ZoneNavSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => CombatSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => SpawnSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => DungeonSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => WorkerSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => FishingSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => FishingPresentationSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => DLCSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() => PlayerIdentificationColorSync.Instance?.EnableSync()))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(CutsceneSyncPatches.Enable))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(NpcInteractionSyncPatches.Enable))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(() =>
                {
                    if (SteamP2PManager.Instance != null)
                    {
                        SteamP2PManager.Instance.OnCutsceneWalkToReceived -= OnCutsceneWalkToReceived;
                        SteamP2PManager.Instance.OnCutsceneWalkToReceived += OnCutsceneWalkToReceived;
                    }
                }))
                return failed(hostClient, exactLocalPlayer);
            if (!startupStep(EnsureCameraFollowsLocalPlayer))
                return failed(hostClient, exactLocalPlayer);

            CoopMod.Logger.LogInfo("[OnlineCoopManager] Online co-op enabled as HOST");
            if (guarded && !current())
                return failed(hostClient, exactLocalPlayer);
            if (guarded)
                nativeStartupHostActivationPeerRecord = hostClient;
            activationPendingCompletion = guarded;
            return true;
            }
            finally
            {
                // Every callback-capable stage can throw. Release only this
                // exact operation's in-flight peer and host projection; never
                // leave a claimed marker stuck, and never clear state when a
                // successor has replaced the manager's claim or local actor.
                if (guarded && !activationPendingCompletion && ReferenceEquals(
                        nativeStartupHostActivationClaim, operationClaim))
                {
                    try
                    {
                        RollbackNativeStartupHostSecondaryRecords(
                            operationClaim);
                    }
                    catch (Exception)
                    {
                        // Preserve the callback's original exception/result.
                    }
                    if (ReferenceEquals(nativeStartupHostActivationClaim,
                            operationClaim))
                    {
                        try
                        {
                            if (hostClient != null)
                                remotePeerRecords?.Release(hostClient.Key,
                                    hostClient,
                                    PeerRecordReleaseReason.Cancelled);
                        }
                        catch (Exception)
                        {
                            // Preserve the callback's original exception/result.
                        }
                    }
                    // Release may invoke native teardown callbacks. They can
                    // install a new operation on this manager while reusing
                    // the same still-live local component. Recheck ownership
                    // before the old unwind changes the successor projection.
                    if (ReferenceEquals(nativeStartupHostActivationClaim,
                            operationClaim))
                    {
                        try
                        {
                            if (ReferenceEquals(nativeStartupHostActivationPeerRecord,
                                    hostClient))
                                nativeStartupHostActivationPeerRecord = null;
                            if (hostStatePublished && IsHost && ReferenceEquals(localPlayer,
                                    exactLocalPlayer))
                            {
                                IsOnlineCoopEnabled = false;
                                localPlayer = null;
                                IsHost = false;
                            }
                        }
                        catch (Exception)
                        {
                            // Cleanup is best-effort and must not mask a failure.
                        }
                        Interlocked.CompareExchange(
                            ref nativeStartupHostActivationClaim, null,
                            operationClaim);
                    }
                }
            }
        }

        internal bool CompleteNativeStartupHostActivation(object operationClaim,
            PlayerComponent exactLocalPlayer)
        {
            SecondaryRemotePeer selectedPeer = null;
            if (operationClaim == null || exactLocalPlayer == null ||
                !ReferenceEquals(nativeStartupHostActivationClaim, operationClaim) ||
                !IsOnlineCoopEnabled || !IsHost ||
                !ReferenceEquals(localPlayer, exactLocalPlayer) ||
                nativeStartupHostActivationPeerRecord == null ||
                !nativeStartupHostActivationPeerRecord.SpawnComplete ||
                remotePeerRecords == null ||
                remotePeerRecords.SelectedKey !=
                    nativeStartupHostActivationPeerRecord.Key ||
                !remotePeerRecords.TryGetHeld(
                    nativeStartupHostActivationPeerRecord.Key,
                    out selectedPeer) ||
                !ReferenceEquals(selectedPeer,
                    nativeStartupHostActivationPeerRecord))
                return false;

            NativeStartupHostSecondaryRecordJournal<SecondaryRemotePeer> journal =
                nativeStartupHostSecondaryRecordJournal;
            if (journal == null ||
                !ReferenceEquals(journal.OwnerClaim, operationClaim) ||
                !ReferenceEquals(journal.Store, remotePeerRecords))
                return false;

            if (Interlocked.CompareExchange(
                    ref nativeStartupHostActivationClaim, null, operationClaim) !=
                operationClaim)
                return false;

            if (ReferenceEquals(nativeStartupHostSecondaryRecordJournal,
                    journal))
                Interlocked.CompareExchange(
                    ref nativeStartupHostSecondaryRecordJournal, null, journal);
            journal.Forget();
            return true;
        }

        internal bool RetireNativeStartupHostActivation(object operationClaim,
            PlayerComponent exactLocalPlayer)
        {
            if (operationClaim == null ||
                !ReferenceEquals(nativeStartupHostActivationClaim, operationClaim))
                return false;

            SecondaryRemotePeer exactPeer = nativeStartupHostActivationPeerRecord;
            try
            {
                RollbackNativeStartupHostSecondaryRecords(operationClaim);
            }
            catch (Exception)
            {
                // Keep the exact activation claim fail-closed if cleanup
                // cannot prove its owner/store, but do not mask retirement.
            }
            if (!ReferenceEquals(nativeStartupHostActivationClaim,
                    operationClaim))
                return false;

            if (exactPeer != null)
            {
                try
                {
                    remotePeerRecords?.Release(exactPeer.Key, exactPeer,
                        PeerRecordReleaseReason.Cancelled);
                }
                catch (Exception)
                {
                    // Retiring a failed receipt must not mask the callback
                    // that caused retirement. Keep the claim fail-closed.
                    return false;
                }
            }

            if (!ReferenceEquals(nativeStartupHostActivationClaim, operationClaim))
                return false;
            if (ReferenceEquals(nativeStartupHostActivationPeerRecord, exactPeer))
                nativeStartupHostActivationPeerRecord = null;
            if (IsHost && ReferenceEquals(localPlayer, exactLocalPlayer))
            {
                IsOnlineCoopEnabled = false;
                localPlayer = null;
                IsHost = false;
            }
            return Interlocked.CompareExchange(
                    ref nativeStartupHostActivationClaim, null, operationClaim) ==
                operationClaim;
        }
    }
}
