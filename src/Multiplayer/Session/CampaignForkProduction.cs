using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.Utils;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Binds the explicit fork ("Save as new campaign") to the running game for a solo host, on
    /// the typed host-save setting (<c>[Network] EnableTypedHostSave</c>, on by default): with it
    /// off there is no fork.
    /// <para>
    /// Every seam is filled from the live session and the campaign store exactly as the host
    /// checkpoint fills its own: the census from the accepted session's passive facts, the live
    /// head through the session-keyed enrollment binding, the host's record from the profile's own
    /// checkpoint serializer, the native bytes from <c>CheckpointNativeCapture</c>, the typed
    /// admission from the ingress profile and the typed capsule reader. The readings are a copy of
    /// <c>HostCheckpointProduction</c>'s, because that file belongs to the multi-player save
    /// slices; the two should share them once those land. Only the last two seams differ: the
    /// typed FORK publisher, and the installer that selects the new campaign by its own local
    /// anchor and writes its own <c>coop_&lt;id&gt;</c> slot.
    /// </para>
    /// <para>
    /// The running session never moves: it stays on the source campaign, its slot object, its
    /// receipt and its enrollment binding are not read for writing, and nothing here writes the
    /// source campaign's head, slot or history. The new campaign is a separate save in the list.
    /// </para>
    /// </summary>
    internal static class CampaignForkProduction
    {
        // The identity of the one running session a coordinator belongs to. A different game,
        // save, slot or session builds a new coordinator; the old one is dropped.
        private sealed class Binding
        {
            // Weak, so a finished session's world is not kept alive by its fork coordinator.
            internal WeakReference GameRef;
            internal WeakReference SaveRef;
            internal WeakReference SlotRef;
            internal SteamP2PManager Transport;
            internal ActorOperationSessionBinding Session;
            internal Guid CampaignId;
            internal HostCheckpointSessionCensus Census;
            internal CampaignForkCoordinator Coordinator;
        }

        private static Binding current;

        /// <summary>The typed host save setting (on by default). A read that fails is off.</summary>
        internal static bool IsEnabled
        {
            get
            {
                try { return ModConfig.EnableTypedHostSave != null && ModConfig.EnableTypedHostSave.Value; }
                catch (Exception) { return false; }
            }
        }

        /// <summary>
        /// Runs one "Save as new campaign" of the running campaign and answers how it ended. The
        /// caller (the save entry) has already validated that this is the host of the running
        /// game's session slot and that no remote peer is admitted. Main thread only: it
        /// serializes the native world.
        /// </summary>
        internal static NewCampaignForkAnswer Run(MainGame game, GameSave save,
            SaveSlotData sessionSlot, ActorOperationSessionBinding session)
        {
            try
            {
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                if (!MainGame.game_started || game == null || save == null ||
                    sessionSlot == null || session == null || transport == null ||
                    !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, save) ||
                    !ReferenceEquals(game.save_slot, sessionSlot) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, session))
                    return NewCampaignForkAnswer.NotCreated("the session changed");
                if (session.Role != ActorOperationSessionRole.Host ||
                    session.LocalActorSteamId != session.HostSteamId)
                    return NewCampaignForkAnswer.NotCreated(
                        CampaignForkResult.ReasonText(CampaignForkReason.NotHost));
                // The caller is the authenticated host of the running session. The fork's own
                // coordinator never consults the checkpoint service, so a cleanup that holds this
                // campaign's store lease is asked to stop here (and waited for, at most the
                // coordinator's bound) before anything of the fork meets that lease. This comes before
                // the binding: building it for the first fork of a session reads the slot receipt, which
                // needs the catalog lease the cleanup holds, and would refuse with a false reason.
                CheckpointAutoRetentionHost.StopCleanupForSave();
                if (!TryGetBinding(game, save, sessionSlot, transport, session,
                        out Binding binding, out string refusal))
                    return NewCampaignForkAnswer.NotCreated(refusal);

                // The host's own request, from the accepted session's census. A session with
                // another player admitted has no census here, and a fork of it comes later.
                if (!binding.Census.TryRead(out HostCheckpointCensus census) || census == null)
                    return NewCampaignForkAnswer.NotCreated(CampaignForkResult.ReasonText(
                        binding.Census.LastRefusal == HostCheckpointCensusRefusal.RemotePlayerAdmitted
                            ? CampaignForkReason.RemotePlayerAdmitted
                            : CampaignForkReason.CensusUnavailable));
                if (!HostCheckpointRequest.TryCreate(census.HostSteamId, census.AcceptedSessionId,
                        out HostCheckpointRequest request))
                    return NewCampaignForkAnswer.NotCreated(
                        CampaignForkResult.ReasonText(CampaignForkReason.InvalidRequest));
                if (!HostCheckpointProduction.TryBeginWorkerCheckpoint(session,
                        out ZombieWorkerBook.CheckpointLease workerCheckpoint, out refusal))
                    return NewCampaignForkAnswer.NotCreated(refusal);
                try { return binding.Coordinator.Request(request).ToAnswer(); }
                finally { workerCheckpoint?.Dispose(); }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[CampaignFork] The fork failed: " + ex);
                return NewCampaignForkAnswer.CommitUncertain("it failed unexpectedly (" +
                    ex.GetType().Name + ")");
            }
        }

        // ------------------------------------------------------------------------
        // The coordinator of one running session

        private static bool TryGetBinding(MainGame game, GameSave save, SaveSlotData slot,
            SteamP2PManager transport, ActorOperationSessionBinding session,
            out Binding binding, out string refusal)
        {
            binding = null;
            Binding existing = current;
            if (existing != null && ReferenceEquals(existing.GameRef.Target, game) &&
                ReferenceEquals(existing.SaveRef.Target, save) &&
                ReferenceEquals(existing.SlotRef.Target, slot) &&
                ReferenceEquals(existing.Transport, transport) &&
                ReferenceEquals(existing.Session, session))
            {
                binding = existing;
                refusal = string.Empty;
                return true;
            }

            current = null;
            if (!TryCreateBinding(game, save, slot, transport, session, out Binding created,
                    out refusal))
                return false;
            current = created;
            binding = created;
            return true;
        }

        private static bool TryCreateBinding(MainGame game, GameSave save, SaveSlotData slot,
            SteamP2PManager transport, ActorOperationSessionBinding session,
            out Binding binding, out string refusal)
        {
            binding = null;
            refusal = "this game was not opened from a campaign checkpoint save";
            string folder;
            try { folder = PlatformSpecific.GetSaveFolder(); }
            catch (Exception)
            {
                refusal = "the native save folder is unavailable";
                return false;
            }

            // The slot's receipt names the campaign, its store and its catalog. They do not
            // change when the campaign continues, so it is read once for this session.
            if (!CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(slot, folder,
                    out CheckpointNativeMaterializationReadReceipt receipt) ||
                receipt == null || receipt.Record == null)
                return false;

            string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(receipt.CatalogRoot,
                receipt.StoreId);
            if (!CheckpointNativeMaterializationIntentOwner.TryCreateFork(
                    receipt.CatalogRoot, storeRoot, folder, receipt.StoreId,
                    out CheckpointNativeMaterializationIntentOwner intentOwner))
            {
                refusal = "the native-slot recovery intent could not be set up";
                return false;
            }
            var created = new Binding
            {
                GameRef = new WeakReference(game),
                SaveRef = new WeakReference(save),
                SlotRef = new WeakReference(slot),
                Transport = transport,
                Session = session,
                CampaignId = receipt.CampaignId
            };

            // Precondition: Run() refuses a null session (line 70-71) before TryGetBinding reaches this point.
            if (session == null || !CompleteCheckpointTypedAdmission.TryCreate(
                    new NativeSavePreflightAdmission(NativeSaveIngressProfile.TryGetBinaryProfile,
                        announceLoadingHold: false),
                    new TypedCapsuleCharacterAdmission(),
                    new NativeArtifactEvidenceBinding(session.HostSteamId, receipt.CampaignId,
                        () => ReferenceEquals(current, created),
                        NativeArtifactDecodeAdapter.CreateProvider()),
                    out CompleteCheckpointTypedAdmission admission))
            {
                refusal = "the typed admission could not be built";
                return false;
            }

            created.Census = new HostCheckpointSessionCensus(ReadSessionFacts);
            var seams = new CampaignForkSeams
            {
                Census = created.Census,
                LiveHead = new HostCheckpointReaderLiveHead(
                    (out CampaignRevisionReference head) => ReadLiveHead(created, out head)),
                Parents = new StoreHostCheckpointParentSource(storeRoot),
                Records = new HostCheckpointHostRecords(ProduceHostRecord),
                Capture = new HostCheckpointNativeCaptureAdapter(CaptureNative, RefuseNativeInfo,
                    rootDigestFunc: NativeRootDigestProduction.ReadRootMemberDigests),
                GrantTips = new StoreHostCheckpointGrantTips(storeRoot),
                Positions = JoinerProfileManager.TryBuildCheckpointCharacterPositions,
                Admission = admission,
                Publisher = new TypedCampaignForkPublisher(),
                Installer = new CampaignForkLocalInstaller(receipt.CatalogRoot, receipt.StoreId,
                    folder),
                MaterializationIntent = intentOwner
            };
            if (!CampaignForkCoordinator.TryCreate(seams, storeRoot, null, null,
                    () => created.Census.LastRefusal, out CampaignForkCoordinator coordinator))
            {
                refusal = "the fork could not be set up";
                return false;
            }

            created.Coordinator = coordinator;
            binding = created;
            refusal = string.Empty;
            return true;
        }

        // ------------------------------------------------------------------------
        // Census: passive facts of the accepted session

        // No Steam or native query, no lease and no store read: the census runs inside the
        // stopped-save cut's fence and under the publication lease.
        private static bool ReadSessionFacts(out ulong lobbyId, out ulong sessionEpoch,
            out ulong hostSteamId, out ulong localActorSteamId, out bool localIsHost,
            out int admittedRemotePlayers)
        {
            lobbyId = 0UL;
            sessionEpoch = 0UL;
            hostSteamId = 0UL;
            localActorSteamId = 0UL;
            localIsHost = false;
            admittedRemotePlayers = 0;

            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            SteamLobbyManager lobby = SteamLobbyManager.ExistingInstance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            if (transport == null || lobby == null || online == null || session == null ||
                !MainGame.game_started || !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId)
                return false;

            // The binding must still be the process-wide current one (a pure in-memory
            // comparison), so a replaced session never reads as the old one.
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
            admittedRemotePlayers = transport.CompletedLobbyPeerAdmissionCount;
            return true;
        }

        // ------------------------------------------------------------------------
        // Live head: the session-keyed enrollment binding, never a global accessor

        private static bool ReadLiveHead(Binding binding, out CampaignRevisionReference head)
        {
            head = null;
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            if (transport == null || session == null ||
                !ReferenceEquals(session, binding.Session) ||
                ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(transport,
                    session, out CampaignOperationBinding bound) !=
                    CampaignOperationBindingStatus.Bound || bound == null)
                return false;
            CampaignRevisionReference admitted = bound.AdmittedHead;
            if (admitted == null || admitted.CampaignId != binding.CampaignId) return false;
            head = admitted;
            return true;
        }

        // ------------------------------------------------------------------------
        // The host's own record

        private static bool ProduceHostRecord(HostCheckpointMemberQuery query,
            out byte[] encodedRecord, out string refusal)
        {
            encodedRecord = null;
            JoinerProfileManager manager = JoinerProfileManager.Instance;
            if (manager == null)
            {
                refusal = "the character profile manager is not running";
                return false;
            }
            return manager.TryProduceHostCheckpointRecord(query, out encodedRecord, out refusal);
        }

        // The typed admission reads the character body with the profile's own reader.
        private sealed class TypedCapsuleCharacterAdmission : ICompleteCheckpointCharacterAdmission
        {
            public bool TryAdmit(byte[] exactRecord, ulong expectedSteamId, Func<bool> isCurrent,
                out CampaignCharacterRecordFrame frame, out CheckpointCharacterPosition position,
                out bool hasExactResiduals, out CampaignCharacterRecordFailure failure)
                => JoinerProfileManager.TryReadTypedCapsule(exactRecord, expectedSteamId,
                    isCurrent, out frame, out position, out _, out hasExactResiduals, out failure);
        }

        // ------------------------------------------------------------------------
        // Native capture

        private static bool CaptureNative(HostCheckpointContext context, out byte[] nativeData,
            out byte[] nativeInfo, out string diagnosticSlot, out string refusal)
        {
            nativeData = null;
            nativeInfo = null;
            diagnosticSlot = null;
            refusal = "the native capture was refused";

            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (transport == null || session == null || online == null ||
                session.Role != ActorOperationSessionRole.Host)
            {
                refusal = "no host session is running";
                return false;
            }

            // Mirrors the capture's own first root check, so the reason is stated: the
            // capture takes the online host world, or the committed solo-host projection
            // of a host alone in its lobby, and nothing else.
            if (!online.IsHost || !(online.IsOnlineCoopEnabled || online.IsSoloHostProjectionActive))
            {
                refusal = "the host world is not ready for a native capture";
                return false;
            }

            if (!SteamIdCharacterResolver.TryResolveLocal(out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure failure) || handle == null ||
                handle.SteamId != session.LocalActorSteamId ||
                !SteamIdCharacterResolver.TryCaptureActorContext(handle,
                    out CharacterActorContext actor, out failure))
            {
                refusal = "the host character could not be resolved (" + failure + ")";
                return false;
            }
            if (!context.IsCurrent())
            {
                refusal = "the session changed before the capture";
                return false;
            }
            if (online.IsOnlineCoopEnabled &&
                !HostCheckpointProduction.HasCurrentWorkerCheckpointLease(session))
            {
                refusal = "the worker checkpoint lease is no longer current";
                return false;
            }
            if (!CheckpointNativeCapture.TryCaptureHost(session, actor,
                    out CheckpointNativeCapture capture, out string error) || capture == null)
            {
                refusal = string.IsNullOrEmpty(error) ? refusal : error;
                return false;
            }

            nativeData = capture.CopyNativeDataBytes();
            nativeInfo = capture.CopyInfoBytes();
            diagnosticSlot = capture.DiagnosticBasename;
            return true;
        }

        // The committed info component is later decoded under native info format 1.
        private static string RefuseNativeInfo(byte[] info)
            => CheckpointNativeMetadata.TryDecode(info, out _, out string error)
                ? null
                : string.IsNullOrEmpty(error) ? "undecodable slot info" : error;
    }

    /// <summary>
    /// The product's route for "Save as new campaign". The product partial of the save entry
    /// (<c>CampaignSaveManifestPatches.NewCampaignForkRoute.cs</c>) supplies the one shared
    /// instance; the entry in <c>CampaignSaveManifestPatches.SaveAsNewCampaign.cs</c> consults it
    /// only for the authenticated host of the running game's session slot, with no remote peer
    /// admitted.
    /// </summary>
    internal sealed class HostNewCampaignForkRoute : IManagedSlotNewCampaignFork
    {
        internal static readonly HostNewCampaignForkRoute Shared = new HostNewCampaignForkRoute();

        public bool IsEnabled => CampaignForkProduction.IsEnabled;

        public NewCampaignForkAnswer Fork(MainGame game, GameSave save, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session)
            => CampaignForkProduction.Run(game, save, sessionSlot, session);
    }
}
