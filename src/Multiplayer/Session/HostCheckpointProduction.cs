using System;
using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.Utils;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Binds the host checkpoint coordinator to the running game for a solo host (a
    /// roster of one), behind the default-off <c>EnableHostCheckpoint</c> setting.
    /// <para>
    /// Every seam is filled from the live session and the campaign store:
    /// the census from the accepted session's passive facts, the live head through
    /// the session-keyed enrollment binding, the host's record from the profile's own
    /// checkpoint serializer, the native bytes from <c>CheckpointNativeCapture</c>,
    /// the receipts from the interval store, the positions from the profile reader,
    /// the typed admission from the ingress profile and the typed capsule reader, and
    /// the slot from the materialization store. The game-independent rules for each
    /// live in <c>HostCheckpointAdapters.cs</c> and <c>HostCheckpointService.cs</c>.
    /// </para>
    /// <para>
    /// Two callers build and use the one service of a session. The host-only debug
    /// command (default-off <c>[Debug] EnableHostCheckpoint</c>) runs one checkpoint and
    /// prints the answer. The host's own plain save of a typed campaign
    /// (<c>[Network] EnableTypedHostSave</c>, on by default) runs the same checkpoint
    /// through <see cref="HostTypedSaveRoute"/>, only while the host is the whole roster.
    /// With the first setting off the command is unknown; with the second off the plain
    /// save is exactly the interim redirect.
    /// </para>
    /// </summary>
    internal static partial class HostCheckpointProduction
    {
        private const float WriterNoticeSpacingSeconds = 2f;

        // The identity of the one running session a service belongs to. A different
        // game, save, slot or session builds a new service; the old one is retired.
        private sealed class Binding
        {
            // Weak, so a finished session's world is not kept alive by its checkpoint service.
            internal WeakReference GameRef;
            internal WeakReference SaveRef;
            internal WeakReference SlotRef;
            internal SteamP2PManager Transport;
            internal ActorOperationSessionBinding Session;
            internal string NativeFolder;
            internal string CatalogRoot;
            internal string StoreRoot;
            internal string Basename;
            internal Guid CampaignId;
            internal Guid StoreId;
            internal ulong SelectionGeneration;
            internal ActiveCampaignSelectionRecord Selection;
            internal CheckpointNativeMaterializationKind Kind;
            internal HostCheckpointSessionCensus Census;
            internal HostCheckpointService Service;
            internal MultiplayerSaveHostRuntime Runtime;
        }

        private static Binding current;
        private static bool writerNoticeInstalled;
        private static float lastWriterNoticeAt = float.MinValue;

        /// <summary>The default-off setting. A read that fails is off.</summary>
        internal static bool IsEnabled
        {
            get
            {
                try { return ModConfig.EnableHostCheckpoint != null && ModConfig.EnableHostCheckpoint.Value; }
                catch (Exception) { return false; }
            }
        }

        /// <summary>The typed host save setting (on by default). A read that fails is off.</summary>
        internal static bool IsTypedSaveEnabled
        {
            get
            {
                try { return ModConfig.EnableTypedHostSave != null && ModConfig.EnableTypedHostSave.Value; }
                catch (Exception) { return false; }
            }
        }

        /// <summary>
        /// Runs the host's own plain save as a checkpoint of the running campaign. The
        /// caller (the save entry) has already validated the host, the session slot and the
        /// roster; this binds to the same objects and answers how the typed save ended.
        /// Main thread only: it serializes the native world.
        /// </summary>
        internal static TypedHostSaveAnswer RunPlainSave(MainGame game, GameSave save,
            SaveSlotData sessionSlot, ActorOperationSessionBinding session)
            => RunPlainSave(game, save, sessionSlot, session, Guid.Empty);

        /// <summary>
        /// As above; a non-empty <paramref name="newCampaignId"/> saves the running game as that
        /// separate new campaign (a named save that keeps every other save).
        /// </summary>
        internal static TypedHostSaveAnswer RunPlainSave(MainGame game, GameSave save,
            SaveSlotData sessionSlot, ActorOperationSessionBinding session, Guid newCampaignId)
        {
            try
            {
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                if (!MainGame.game_started || game == null || save == null ||
                    sessionSlot == null || session == null || transport == null ||
                    !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, save) ||
                    !ReferenceEquals(game.save_slot, sessionSlot) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, session))
                    return TypedHostSaveAnswer.NotSaved("the session changed");
                return RunPlainSaveThroughWorkerCheckpoint(session,
                    (out HostCheckpointService service, out string refusal) =>
                    {
                        service = null;
                        if (!TryGetBinding(out Binding binding, out refusal)) return false;
                        service = binding.Service;
                        return service != null;
                    }, newCampaignId, out _, out _);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[HostCheckpoint] The host save failed: " + ex);
                return TypedHostSaveAnswer.CommitUncertain("it failed unexpectedly (" +
                    ex.GetType().Name + ")");
            }
        }

        /// <summary>
        /// Runs one checkpoint of the running campaign on the local host's own authority
        /// and words the answer. Main thread only: it serializes the native world.
        /// </summary>
        internal static HostCheckpointOperatorReport Run()
        {
            try
            {
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
                if (!HostCheckpointCommandPolicy.TryAuthorize(IsEnabled,
                        MainGame.game_started && MainGame.me?.save != null && session != null,
                        session != null && session.Role == ActorOperationSessionRole.Host &&
                            session.LocalActorSteamId == session.HostSteamId,
                        out string denied))
                    return Rejected(denied);
                if (!TryBeginWorkerCheckpoint(session, out ZombieWorkerBook.CheckpointLease workerCheckpoint,
                        out string refusal))
                    return Rejected(refusal);
                try
                {
                    if (!TryGetBinding(out Binding binding, out refusal))
                        return Rejected(refusal);
                    return binding.Service.RunForLocalHost();
                }
                finally { workerCheckpoint?.Dispose(); }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[HostCheckpoint] The request failed: " + ex);
                return new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Failed,
                    "Checkpoint failed: unexpected " + ex.GetType().Name + ".", string.Empty,
                    false, null);
            }
        }

        /// <summary>Retires the running service, if any, when its session ends.</summary>
        internal static void Retire()
        {
            Binding old = current;
            current = null;
            if (old == null) return;
            // A binding that has rounds retires through its runtime: the open round is cancelled
            // first, so the world is thawed before the holds go.
            if (old.Runtime != null) old.Runtime.Retire();
            else old.Service.Retire();
        }

        private static HostCheckpointOperatorReport Rejected(string reason)
            => new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Rejected,
                "Checkpoint rejected: " + reason + ".", string.Empty, false, null);

        // ------------------------------------------------------------------------
        // The service of one running session

        private static bool TryGetBinding(out Binding binding, out string refusal)
        {
            binding = null;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            SaveSlotData slot = game?.save_slot;
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            if (!MainGame.game_started || game == null || save == null || slot == null ||
                transport == null || session == null)
            {
                refusal = "no campaign session is running";
                return false;
            }
            if (!HostCheckpointCommandPolicy.TryAuthorize(true, true,
                    session.Role == ActorOperationSessionRole.Host &&
                        session.LocalActorSteamId == session.HostSteamId, out refusal))
                return false;

            // The coordinator's first binding is a load-side event: a startup
            // cleanup must finish before a save can begin under it, and no later
            // startup cleanup may run once this campaign's checkpoint is in use.
            if (!CheckpointLoadAdmission.TryBeginLoad(out refusal))
                return false;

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

            Retire();
            if (!TryCreateBinding(game, save, slot, transport, session, out Binding created,
                    out refusal))
                return false;
            current = created;
            binding = created;
            return true;
        }

        /// <summary>
        /// Claims the exact active host campaign's checkpoint maintenance slot for
        /// the explicit empty-grant-directory cleanup. This does not bind a new
        /// session: it requires the existing game, save, slot, transport, actor
        /// session, host lobby and stored selection to still match the current
        /// binding. The caller must pair success with <see cref="HostCheckpointService.EndRetention"/>.
        /// </summary>
        internal static bool TryBeginExplicitRetentionMaintenance(
            out HostCheckpointService service, out string catalogRoot,
            out string storeRoot, out Guid storeId,
            out ActiveCampaignSelectionRecord selection, out string refusal)
        {
            service = null;
            catalogRoot = null;
            storeRoot = null;
            storeId = Guid.Empty;
            selection = null;
            refusal = "no current host campaign is bound";

            Binding binding = current;
            MainGame game = MainGame.me;
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            SteamLobbyManager lobby = SteamLobbyManager.ExistingInstance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            string currentNativeFolder = null;
            try { currentNativeFolder = PlatformSpecific.GetSaveFolder(); }
            catch (Exception) { /* an unavailable native folder refuses maintenance */ }
            if (!MainGame.game_started || game == null || game.save == null ||
                game.save_slot == null || binding == null || binding.Service == null ||
                transport == null || lobby == null || online == null || session == null ||
                !ReferenceEquals(binding.GameRef.Target, game) ||
                !ReferenceEquals(binding.SaveRef.Target, game.save) ||
                !ReferenceEquals(binding.SlotRef.Target, game.save_slot) ||
                !ReferenceEquals(binding.Transport, transport) ||
                !ReferenceEquals(binding.Session, session) || !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId || !lobby.IsHost ||
                !online.IsHost || session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != session.HostSteamId ||
                !ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId,
                    out ActorOperationSessionBinding liveSession, out _) ||
                !ReferenceEquals(liveSession, session) || binding.Selection == null ||
                binding.StoreId == Guid.Empty || binding.Selection.StoreId != binding.StoreId ||
                binding.Selection.CampaignId != binding.CampaignId ||
                binding.Selection.Generation != binding.SelectionGeneration ||
                !SameNativeFolder(currentNativeFolder, binding.NativeFolder) ||
                string.IsNullOrEmpty(binding.CatalogRoot) ||
                string.IsNullOrEmpty(binding.StoreRoot))
            {
                refusal = "the active host campaign or its selected store changed";
                return false;
            }

            if (!binding.Service.TryBeginRetention())
            {
                refusal = "the campaign is saving, recovering, or already under maintenance";
                return false;
            }
            if (!binding.Service.IsRetentionStillAdmitted())
            {
                binding.Service.EndRetention();
                refusal = "the host campaign changed while maintenance was starting";
                return false;
            }

            service = binding.Service;
            catalogRoot = binding.CatalogRoot;
            storeRoot = binding.StoreRoot;
            storeId = binding.StoreId;
            selection = binding.Selection;
            refusal = string.Empty;
            return true;
        }

        private static bool SameNativeFolder(string left, string right)
        {
            try
            {
                return !string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right) &&
                    string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                        Path.DirectorySeparatorChar == '\\'
                            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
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

            // The slot's receipt names the selected store and generation. It is read once:
            // after the first checkpoint rewrites the slot it is no longer current, and the
            // store's own leases bind every later step to the exact selection and head.
            if (!CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(slot, folder,
                    out CheckpointNativeMaterializationReadReceipt receipt) ||
                receipt == null || receipt.Record == null)
                return false;
            ICheckpointPublicationFiles storage =
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (!ActiveCampaignSelectionStore.TryReadSelection(receipt.CatalogRoot,
                    receipt.CampaignId, storage,
                    out ActiveCampaignSelectionRecord selection, out _) || selection == null ||
                selection.StoreId != receipt.StoreId ||
                selection.Generation != receipt.SelectionGeneration ||
                selection.AnchorKind != receipt.Record.AnchorKind ||
                !selection.AnchorReference.Equals(receipt.Record.AnchorReference))
            {
                refusal = "the campaign selection no longer matches the opened save slot";
                return false;
            }

            var created = new Binding
            {
                GameRef = new WeakReference(game),
                SaveRef = new WeakReference(save),
                SlotRef = new WeakReference(slot),
                Transport = transport,
                Session = session,
                NativeFolder = folder,
                CatalogRoot = receipt.CatalogRoot,
                StoreRoot = CheckpointReplicaInstallStore.StoreRootPath(receipt.CatalogRoot,
                    receipt.StoreId),
                Basename = receipt.Basename,
                CampaignId = receipt.CampaignId,
                StoreId = receipt.StoreId,
                SelectionGeneration = receipt.SelectionGeneration,
                Selection = selection,
                // Every new host checkpoint advances the selected campaign,
                // even when the loaded receipt is the revision-one Fork record.
                // Carrying the source receipt's Fork kind forward would make the
                // new Continue intent disagree with its materialization receipt.
                Kind = CheckpointNativeMaterializationKind.Continue
            };

            if (!CheckpointNativeMaterializationIntentOwner.TryCreateContinue(
                    receipt.CatalogRoot, CheckpointReplicaInstallStore.StoreRootPath(
                        receipt.CatalogRoot, receipt.StoreId), folder, receipt.StoreId,
                    selection, out CheckpointNativeMaterializationIntentOwner intentOwner))
            {
                refusal = "the native-slot recovery intent could not be set up";
                return false;
            }

            // A save as a separate new campaign (a named save that keeps every other save) is the
            // fork route's own publication and install, run by this same service. Without its
            // recovery intent the service still saves the running campaign; only new saves refuse.
            if (!CheckpointNativeMaterializationIntentOwner.TryCreateFork(receipt.CatalogRoot,
                    created.StoreRoot, folder, receipt.StoreId,
                    out CheckpointNativeMaterializationIntentOwner newCampaignIntent))
                newCampaignIntent = null;

            // Precondition: TryGetBinding refuses a null session before this point ("no campaign session is running").
            if (session == null || !CompleteCheckpointTypedAdmission.TryCreate(
                    new NativeSavePreflightAdmission(NativeSaveIngressProfile.TryGetBinaryProfile,
                        announceLoadingHold: false),
                    new TypedCapsuleCharacterAdmission(),
                    new NativeArtifactEvidenceBinding(session.HostSteamId, receipt.CampaignId,
                        () => NativeCaptureTargetIsCurrent(created),
                        NativeArtifactDecodeAdapter.CreateProvider()),
                    out CompleteCheckpointTypedAdmission admission))
            {
                refusal = "the typed admission could not be built";
                return false;
            }

            created.Census = CreateCensus();
            var seams = new HostCheckpointSeams
            {
                Census = created.Census,
                LiveHead = new HostCheckpointReaderLiveHead(
                    (out CampaignRevisionReference head) => ReadLiveHead(created, out head)),
                Parents = new StoreHostCheckpointParentSource(created.StoreRoot),
                Records = CreateMemberRecords(),
                Capture = new HostCheckpointNativeCaptureAdapter(CaptureNative, RefuseNativeInfo,
                    nativeTargetIsCurrent: () => NativeCaptureTargetIsCurrent(created),
                    rootDigestFunc: NativeRootDigestProduction.ReadRootMemberDigests),
                GrantTips = new StoreHostCheckpointGrantTips(created.StoreRoot),
                Receipts = new HostCheckpointIntervalReceipts(
                    (HostCheckpointContext context, out bool hasInterval, out string why) =>
                        ProbeInterval(created, context, out hasInterval, out why)),
                Positions = JoinerProfileManager.TryBuildCheckpointCharacterPositions,
                Admission = admission,
                Publisher = new TypedHostCheckpointPublisher(),
                PublicationTarget = new HostCheckpointNativeTargetSource(
                    created.CatalogRoot, created.CampaignId, created.StoreId,
                    created.SelectionGeneration, created.NativeFolder,
                    CompleteCheckpointNativeTargetKind.Continue,
                    () => PlatformSpecific.GetSaveFolder()),
                Materializer = new HostCheckpointSlotMaterializer(
                    (CampaignRevisionReference published,
                        out CampaignRevisionReference materialized, out string name,
                        out string why) =>
                        WriteSlot(created, published, out materialized, out name, out why)),
                MaterializationIntent = intentOwner,
                NewCampaignPublisher = newCampaignIntent == null ? null : new TypedCampaignForkPublisher(),
                NewCampaignInstaller = newCampaignIntent == null ? null
                    : new CampaignForkLocalInstaller(created.CatalogRoot, created.StoreId, folder),
                NewCampaignMaterializationIntent = newCampaignIntent
            };
            if (!HostCheckpointService.TryCreate(seams, HostCheckpointPolicy.HostOwnSaves,
                    created.StoreRoot, created.CampaignId, null, null,
                    () => created.Census.LastRefusal,
                    () => ReferenceEquals(SteamP2PManager.ExistingInstance?.WorldEntryAdmissionSession,
                        created.Session),
                    // The plain save and the command hold the interval writer exactly as a round does.
                    new RoundIntervalGuard(created),
                    out HostCheckpointService service))
            {
                refusal = "the checkpoint service could not be built";
                return false;
            }

            created.Service = service;
            if (!TryAttachRounds(created, service, out refusal))
            {
                service.Retire();
                return false;
            }
            service.PublicationObserver = () =>
                CheckpointAutoRetentionHost.RequestAfterPublication(service);
            // The party is told the exact head the save committed and the manifest that
            // was committed for it, not a head read back from the live session: the
            // coordinator rebuilds its transaction from that manifest.
            service.PublishedHeadObserver = (publishedHead, publishedManifest) =>
            {
                if (ReferenceEquals(current, created) && publishedHead != null &&
                    publishedHead.CampaignId == created.CampaignId)
                    OnlineCoopManager.Instance?.NoteHostPartyHeadPublished(
                        created.Session, publishedHead, publishedManifest);
            };
            service.BindWriterHold();
            SaveCutItemHold.SetLog(line => CoopMod.Logger.LogWarning(line));
            service.BindItemHold();
            InstallWriterNotice();
            binding = created;
            refusal = string.Empty;
            return true;
        }

        // ------------------------------------------------------------------------
        // Census: passive facts of the accepted session

        // No Steam or native query, no lease and no store read: the census runs inside
        // the stopped-save cut's fence and under the publication lease.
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
            if (online.IsOnlineCoopEnabled)
            {
                if (!HasCurrentWorkerCheckpointLease(session))
                {
                    refusal = "the worker checkpoint lease is no longer current";
                    return false;
                }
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

        // The capture belongs to the exact running session and managed slot receipt
        // the binding was opened from. A changed session, slot object, campaign,
        // store, selection generation, basename or native folder refuses before or
        // after the native capture, so a callback cannot switch the world the
        // checkpoint is about to publish.
        private static bool NativeCaptureTargetIsCurrent(Binding binding)
        {
            if (binding == null || !MainGame.game_started) return false;
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            MainGame game = MainGame.me;
            if (transport == null || game == null ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, binding.Session) ||
                !ReferenceEquals(game.save_slot, binding.SlotRef.Target)) return false;
            string folder;
            try { folder = PlatformSpecific.GetSaveFolder(); }
            catch (Exception) { return false; }
            if (!string.Equals(folder, binding.NativeFolder, StringComparison.Ordinal) ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    binding.CatalogRoot, folder)) return false;
            if (!CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(game.save_slot,
                    folder, out CheckpointNativeMaterializationReadReceipt receipt) ||
                receipt == null || receipt.Record == null) return false;
            return receipt.CampaignId == binding.CampaignId &&
                receipt.StoreId == binding.StoreId &&
                receipt.SelectionGeneration == binding.SelectionGeneration &&
                string.Equals(receipt.Basename, binding.Basename, StringComparison.Ordinal) &&
                string.Equals(receipt.CatalogRoot, binding.CatalogRoot, StringComparison.Ordinal);
        }

        // The committed info component is later decoded under native info format 1.
        private static string RefuseNativeInfo(byte[] info)
            => CheckpointNativeMetadata.TryDecode(info, out _, out string error)
                ? null
                : string.IsNullOrEmpty(error) ? "undecodable slot info" : error;

        // ------------------------------------------------------------------------
        // Receipts: the interval store must show no interval

        private static bool ProbeInterval(Binding binding, HostCheckpointContext context,
            out bool hasInterval, out string refusal)
        {
            hasInterval = false;
            refusal = "the interval store could not be read";
            ICheckpointPublicationFiles files = CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (!ActiveCampaignSelectionStore.TryReadSelection(binding.CatalogRoot,
                    binding.CampaignId, files, out ActiveCampaignSelectionRecord selection, out _) ||
                selection == null || selection.StoreId != binding.StoreId ||
                selection.Generation != binding.SelectionGeneration)
            {
                refusal = "the campaign is no longer selected at the slot's store and generation";
                return false;
            }
            // Three answers: an interval, none, or a store that could not be read. The last is a
            // refusal that says so; it is never reported as an interval.
            switch (CampaignNewcomerEnrollmentPublication.ClassifyInterval(
                binding.CatalogRoot, binding.StoreRoot, binding.CampaignId,
                selection.InitializationLifecycleId, files))
            {
                case ActorOperationIntervalEvidence.Absent:
                    hasInterval = false;
                    return true;
                case ActorOperationIntervalEvidence.Present:
                    hasInterval = true;
                    return true;
                default:
                    refusal = "the interval store could not be read, so it cannot be shown to be empty";
                    return false;
            }
        }

        // ------------------------------------------------------------------------
        // Materializer: no session fence by design

        // The head is already committed and is never withdrawn, so finishing its slot is
        // mandatory and idempotent. The store binds the write to the exact selection,
        // store and head under its own catalog and store leases and refuses a stale one,
        // so a session fence could only strand a committed head without a slot.
        private static bool WriteSlot(Binding binding, CampaignRevisionReference published,
            out CampaignRevisionReference materialized, out string basename, out string refusal)
        {
            materialized = null;
            basename = null;
            refusal = "the native slot could not be written";
            string folder;
            try { folder = PlatformSpecific.GetSaveFolder(); }
            catch (Exception)
            {
                refusal = "the native save folder is unavailable";
                return false;
            }
            if (published == null || published.CampaignId != binding.CampaignId ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(binding.CatalogRoot,
                    folder))
            {
                refusal = "the native save folder is not the one the campaign was opened from";
                return false;
            }
            if (!CheckpointNativeMaterializationStore.TryMaterialize(binding.CatalogRoot, folder,
                    binding.CampaignId, binding.SelectionGeneration, binding.StoreId, published,
                    binding.Kind, out CheckpointNativeMaterializationReadReceipt receipt,
                    out CheckpointNativeMaterializationFailure failure) || receipt == null)
            {
                refusal = "the native slot could not be written (" + failure + ")";
                return false;
            }
            materialized = receipt.SourceReference;
            basename = receipt.Basename;
            RebindSessionSlot(binding, folder, receipt);
            return true;
        }

        // The running game's own slot object still carries the metadata of the slot it was
        // opened from, and its bound receipt names the slot as it was then. The checkpoint
        // just rewrote that slot, so both move to it: the metadata fields a native save
        // would have prepared, and the fresh receipt. Without this a running join cannot
        // check the slot against its current receipt and a player with no keeper yet could
        // not be enrolled until the save is reopened. The checkpoint itself is saved
        // either way, so a refused rebind is reported, never raised.
        private static void RebindSessionSlot(Binding binding, string folder,
            CheckpointNativeMaterializationReadReceipt receipt)
        {
            if (binding.SlotRef.Target is SaveSlotData slot &&
                CheckpointNativeMaterializationPatches.TryRebindSessionSlotAfterCheckpoint(
                    slot, folder, receipt))
                return;
            CoopMod.Logger.LogWarning("[HostCheckpoint] The session slot could not be rebound " +
                "to the checkpoint just written; a player with no keeper yet cannot join this " +
                "running game until the save is reopened.");
            try
            {
                ChatManager.AddMessage("[System] The checkpoint is saved, but a player who has " +
                    "never joined this campaign cannot join this running game until the save " +
                    "is reopened.");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[HostCheckpoint] Rebind notice: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------------
        // Writers: a visible refusal

        private static void InstallWriterNotice()
        {
            if (writerNoticeInstalled) return;
            SaveCutWriterGate.SetWriterRefusedNotice(ShowWriterRefusedNotice);
            writerNoticeInstalled = true;
        }

        // One chat line per refusal burst; the game shows its own failed-save feedback.
        private static void ShowWriterRefusedNotice()
        {
            // A cleanup that held this writer is asked to stop on every refusal, so the next try is
            // admitted; only the chat line is throttled. The words follow the cause: only an owed
            // native slot is finished by /checkpoint.
            HostCheckpointService service = current?.Service;
            HostCheckpointWriterHold cause = service == null
                ? HostCheckpointWriterHold.None : service.NoteWriterRefused();
            float now = Time.realtimeSinceStartup;
            if (lastWriterNoticeAt != float.MinValue &&
                now - lastWriterNoticeAt < WriterNoticeSpacingSeconds && now >= lastWriterNoticeAt)
                return;
            lastWriterNoticeAt = now;
            ChatManager.AddMessage("[System] " + HostCheckpointService.WriterRefusedWords(cause));
        }
    }

    /// <summary>
    /// The product's typed continuation route for the host's own plain save of a typed
    /// campaign. The product partial of the save entry
    /// (<c>CampaignSaveManifestPatches.TypedHostSaveRoute.cs</c>) supplies the one shared
    /// instance; the entry in <c>CampaignSaveManifestPatches.ManagedSlotFork.cs</c> consults
    /// it only for the authenticated host's save of the running game's session slot with
    /// no remote peer admitted, and falls back to the interim redirect whenever no head
    /// committed.
    /// </summary>
    internal sealed class HostTypedSaveRoute : IManagedSlotTypedSave, IManagedSlotTypedSaveRound,
        IManagedSlotTypedSaveNewCampaign
    {
        internal static readonly HostTypedSaveRoute Shared = new HostTypedSaveRoute();

        public bool IsEnabled => HostCheckpointProduction.IsTypedSaveEnabled;

        public TypedHostSaveAnswer Save(MainGame game, GameSave save, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session)
            => HostCheckpointProduction.RunPlainSave(game, save, sessionSlot, session);

        /// <summary>
        /// A roster of more than the host is saved through a record round only with the multi-member
        /// switch on, which follows the <c>EnableMultiplayerTypedSave</c> setting (on by default). With it
        /// off the entry never asks for a round and a peer admitted keeps the interim redirect.
        /// </summary>
        public bool IsRoundEnabled => IsEnabled && HostCheckpointMultiMember.IsEnabled;

        public bool TryBegin(MainGame game, GameSave save, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session, Action<TypedHostSaveAnswer> completed,
            out TypedHostSaveAnswer immediate)
            => HostCheckpointProduction.TryBeginRoundSave(game, save, sessionSlot, session,
                completed, out immediate);

        public TypedHostSaveAnswer SaveAsNewCampaign(MainGame game, GameSave save,
            SaveSlotData sessionSlot, ActorOperationSessionBinding session, Guid newCampaignId)
            => HostCheckpointProduction.RunPlainSave(game, save, sessionSlot, session, newCampaignId);

        public bool TryBeginAsNewCampaign(MainGame game, GameSave save, SaveSlotData sessionSlot,
            ActorOperationSessionBinding session, Guid newCampaignId,
            Action<TypedHostSaveAnswer> completed, out TypedHostSaveAnswer immediate)
            => HostCheckpointProduction.TryBeginRoundSave(game, save, sessionSlot, session,
                newCampaignId, completed, out immediate);
    }
}
