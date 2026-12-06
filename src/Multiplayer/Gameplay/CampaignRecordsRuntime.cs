using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The untyped glue of the host's campaign records (save design section 3.4 and 3.5). It reads the running
    /// game: the host session, the admitted head, the removal ledger, the death ledger and the clock. All decisions
    /// are in <see cref="CampaignRecordsBinder"/>, which the portable suites compile. Installed with the custody
    /// runtime, ticked during typed pre-game world-entry warmup and retried from <c>CraftSync.ShouldUpdate</c>.
    /// </summary>
    internal static partial class CampaignRecordsRuntime
    {
        // Implemented in CampaignRecordsRuntime.StoreDiagnostics.cs, which the
        // source-linked harnesses do not compile; there the call compiles away.
        static partial void DescribeHostStoreRefusal(ref string reason);

        private static readonly HostSource hostSource = new HostSource();
        private static bool installed;
        /// <summary>
        /// Bind this exact typed host world before a running-join activation can enable its live sync lanes.
        /// A connected lobby peer or pending join is not a live-world member; the presentation roster is.
        /// </summary>
        internal static bool PrepareForRunningGameJoin(SteamP2PManager transport,
            ActorOperationSessionBinding session, WorldEntryLoadAttempt attempt,
            Func<bool> exactAcceptedJoinIsCurrent)
        {
            if (transport == null || session == null || attempt == null || exactAcceptedJoinIsCurrent == null ||
                !MainGame.game_started || session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId == 0UL || session.LocalActorSteamId != session.HostSteamId ||
                !attempt.MatchesSession(session) || attempt.WorldGenerationId == 0UL || attempt.Roster.Count != 2 ||
                !attempt.Contains(session.LocalActorSteamId))
                return false;

            bool IsExactActivationCurrent() =>
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(SteamP2PManager.ExistingInstance, transport) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                transport.ActiveWorldGenerationId == attempt.WorldGenerationId &&
                transport.IsCurrentWorldEntryAdmissionSession(session) &&
                OnlineCoopManager.Instance?.IsHost == true &&
                OnlineCoopManager.Instance.IsOnlineCoopEnabled && MainGame.game_started &&
                exactAcceptedJoinIsCurrent();

            if (!IsExactActivationCurrent()) return false;
            string runningSlot = MainGame.me?.save_slot?.filename_no_extension;
            if (string.IsNullOrWhiteSpace(runningSlot) ||
                !string.Equals(runningSlot, attempt.SaveSlotName, StringComparison.Ordinal)) return false;

            Guid expectedCampaignId;
            switch (SteamP2PManager.ClassifyCheckpointSlot(runningSlot))
            {
                case SteamP2PManager.CheckpointSlotMarker.Legacy:
                    // Raw legacy saves have no campaign records to restore. Preserve their established running-join route;
                    // do not infer campaign identity from a stale or absent typed receipt. The host keeps an in-memory
                    // protective ledger for this world, so pickups, part moves and members' placements are judged.
                    if (CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(MainGame.me.save_slot,
                            PlatformSpecific.GetSaveFolder(), out CheckpointNativeMaterializationReadReceipt legacyReceipt) &&
                        legacyReceipt != null && legacyReceipt.CampaignId != Guid.Empty)
                        return false;
                    return IsExactActivationCurrent() &&
                        TryBindSessionOnlyLedger(session, attempt.WorldGenerationId) && IsExactActivationCurrent();
                case SteamP2PManager.CheckpointSlotMarker.Modern:
                    if (!SteamP2PManager.TryGetCheckpointCampaignId(runningSlot, out expectedCampaignId))
                        return false;
                    break;
                default:
                    return false;
            }

            Install();
            if (!hostSource.TryReadBinding(out CampaignRecordsBinding binding) || binding == null ||
                binding.CampaignId != expectedCampaignId ||
                binding.WorldGenerationId != attempt.WorldGenerationId ||
                binding.LobbyId != session.LobbyId || binding.LocalActorSteamId != session.LocalActorSteamId ||
                binding.HostSteamId != session.HostSteamId || binding.Epoch != session.Epoch ||
                !IsExactActivationCurrent())
                return false;

            bool alreadyBound = CampaignRecordsBinder.IsBoundTo(binding);
            if (!alreadyBound)
            {
                if (hostSource.MembersInLiveWorld) return false;
                CampaignRecordsBinder.Tick();
                if (!IsExactActivationCurrent() ||
                    !hostSource.TryReadBinding(out CampaignRecordsBinding current) ||
                    !binding.SameWorld(current) || hostSource.MembersInLiveWorld ||
                    !CampaignRecordsBinder.IsBoundTo(binding))
                    return false;
            }

            return IsExactActivationCurrent() && CampaignRecordsBinder.IsBoundTo(binding) &&
                hostSource.TryReadBinding(out CampaignRecordsBinding final) && binding.SameWorld(final) &&
                (alreadyBound || !hostSource.MembersInLiveWorld);
        }

        /// <summary>
        /// Restore a typed existing host campaign before the initial lobby world-entry barrier can release.
        /// Other exact routes have no host campaign state to restore here: clients and a one-player host continue
        /// through their existing projections, and an explicit new game or a raw legacy slot with two or more players
        /// binds an in-memory protective ledger for its world (no restore, nothing on disk).
        /// </summary>
        internal static bool PrepareForWorldEntryBarrier(WorldEntryLoadAttempt attempt)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            if (transport == null || session == null || attempt == null || MainGame.game_started ||
                !attempt.MatchesSession(session) || attempt.WorldGenerationId == 0UL ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                !transport.IsCurrentWorldEntryAdmissionSession(session) ||
                !transport.IsCurrentWorldEntryAttempt(attempt))
                return false;

            bool IsExactAttemptCurrent() => !MainGame.game_started &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(SteamP2PManager.ExistingInstance, transport) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
                transport.ActiveWorldGenerationId == attempt.WorldGenerationId &&
                transport.IsCurrentWorldEntryAdmissionSession(session) &&
                transport.IsCurrentWorldEntryAttempt(attempt) && attempt.MatchesSession(session);

            if (!IsExactAttemptCurrent()) return false;
            if (session.Role == ActorOperationSessionRole.Client) return true;
            if (session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId == 0UL || session.LocalActorSteamId != session.HostSteamId)
                return false;

            // Solo hosts keep the ordinary offline projection; WGO replication is not required to complete a
            // one-player startup barrier.
            if (attempt.Roster.Count == 1) return IsExactAttemptCurrent();
            if (attempt.Roster.Count < 2) return attempt.IsNewGame && IsExactAttemptCurrent();
            // New-game attempts carry an explicit empty-slot proof and have no campaign store to restore: the fresh
            // host registers no own-install head. They keep an in-memory protective ledger for this exact world.
            if (attempt.IsNewGame)
                return TryBindSessionOnlyLedger(session, attempt.WorldGenerationId) && IsExactAttemptCurrent();

            MainGame game = MainGame.me;
            SaveSlotData slot = game?.save_slot;
            string runningSlot = slot?.filename_no_extension;
            if (slot == null || string.IsNullOrWhiteSpace(runningSlot) ||
                !string.Equals(runningSlot, attempt.SaveSlotName, StringComparison.Ordinal) ||
                !IsExactAttemptCurrent()) return false;

            Guid expectedCampaignId;
            switch (SteamP2PManager.ClassifyCheckpointSlot(runningSlot))
            {
                case SteamP2PManager.CheckpointSlotMarker.Legacy:
                    // The exact raw legacy slot has no campaign-record section: nothing to restore, so the host keeps
                    // an in-memory protective ledger for this exact world.
                    return IsExactAttemptCurrent() && ReferenceEquals(MainGame.me.save_slot, slot) &&
                        TryBindSessionOnlyLedger(session, attempt.WorldGenerationId) &&
                        IsExactAttemptCurrent() && ReferenceEquals(MainGame.me.save_slot, slot);
                case SteamP2PManager.CheckpointSlotMarker.Modern:
                    if (!SteamP2PManager.TryGetCheckpointCampaignId(runningSlot, out expectedCampaignId))
                        return false;
                    break;
                default:
                    return false;
            }

            // Install before reading: pre-game warmup can be the first typed callback in a fresh process.
            Install();
            if (!IsExactAttemptCurrent() || !ReferenceEquals(MainGame.me, game) ||
                !ReferenceEquals(game.save_slot, slot) ||
                !hostSource.TryReadBinding(out CampaignRecordsBinding binding) || binding == null ||
                binding.CampaignId != expectedCampaignId || binding.LobbyId != session.LobbyId ||
                binding.LocalActorSteamId != session.LocalActorSteamId || binding.HostSteamId != session.HostSteamId ||
                binding.Epoch != session.Epoch || binding.WorldGenerationId != attempt.WorldGenerationId)
                return false;

            if (!CampaignRecordsBinder.IsBoundTo(binding)) CampaignRecordsBinder.Tick();
            return IsExactAttemptCurrent() && ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game.save_slot, slot) && !hostSource.MembersInLiveWorld &&
                CampaignRecordsBinder.IsBoundTo(binding) &&
                hostSource.TryReadBinding(out CampaignRecordsBinding current) && binding.SameWorld(current);
        }

        /// <summary>
        /// Binds the in-memory protective ledger of the current host world, for a world with no campaign store (a typed
        /// new game or a raw legacy save). The world must be exactly the session and generation the caller proved
        /// current; the ledger's appender refuses as soon as that world is no longer the current host world. Typed
        /// worlds never come through here: they keep the durable ledger and stay fail closed until it binds.
        /// </summary>
        private static bool TryBindSessionOnlyLedger(ActorOperationSessionBinding session, ulong worldGenerationId)
        {
            Install();
            if (session == null || worldGenerationId == 0UL ||
                !hostSource.TryReadHostWorld(out CampaignRecordsBinding world) || world == null ||
                world.WorldGenerationId != worldGenerationId || world.LobbyId != session.LobbyId ||
                world.LocalActorSteamId != session.LocalActorSteamId || world.HostSteamId != session.HostSteamId ||
                world.Epoch != session.Epoch) return false;
            return CampaignRecordsBinder.TryBindSessionOnly(world,
                () => hostSource.TryReadHostWorld(out CampaignRecordsBinding current) && world.SameHostWorld(current));
        }

        // Writes one protective record to the admitted head of the running host. The transient Q-B2 path first checks
        // the exact already-verified selection/head pointer; durable appends retain the full current-head path.
        private sealed class HostAppender : ICampaignProtectiveCursorAppender
        {
            internal static readonly HostAppender Instance = new HostAppender();

            public ulong HeadRevision
            {
                get
                {
                    if (hostSource.TryReadAdmittedHeadRevisionFromExactPointer(out ulong revision))
                        return revision;
                    if (!TryGetCurrentStore(out _, out CampaignRevisionReference admitted,
                            out CampaignOperationBinding campaignBinding)) return 0UL;
                    hostSource.RememberVerifiedAdmittedHead(campaignBinding, admitted);
                    return admitted.Revision;
                }
            }

            public bool TryAppend(CampaignRecords entry, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
                out CampaignRecords folded)
                => TryAppend(entry, expiredDropReceipts, null, out folded);

            public bool TryAppend(CampaignRecords entry, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
                CampaignProtectiveAppendCursor protectiveCursor, out CampaignRecords folded)
            {
                folded = null;
                if (protectiveCursor == null && expiredDropReceipts != null && expiredDropReceipts.Count > 0)
                    return false;
                if (!TryGetCurrentStore(out string root, out CampaignRevisionReference admitted))
                {
                    string reason = "the store check did not pass";
                    DescribeHostStoreRefusal(ref reason);
                    CampaignRecordsBinder.Log?.Invoke("[CampaignRecords] protective append refused: no current store (" +
                        reason + ")");
                    return false;
                }
                if (!CampaignGrantAppendStore.TryAppendProtective(root, admitted, entry,
                        expiredDropReceipts, protectiveCursor, out CampaignGrantTip tip,
                        out CampaignGrantAppendFailure failure) || tip?.Obligations?.Records == null)
                {
                    CampaignRecordsBinder.Log?.Invoke("[CampaignRecords] protective append refused: " + failure);
                    return false;
                }
                folded = tip.Obligations.Records;
                return true;
            }

            private static bool TryGetCurrentStore(out string root, out CampaignRevisionReference admitted)
                => TryGetCurrentStore(out root, out admitted, out _);

            private static bool TryGetCurrentStore(out string root, out CampaignRevisionReference admitted,
                out CampaignOperationBinding currentBinding)
            {
                root = null;
                admitted = null;
                currentBinding = null;
                if (!hostSource.TryReadBinding(out CampaignRecordsBinding binding) || binding == null ||
                    !CampaignRecordsBinder.IsBoundTo(binding) ||
                    !HostSource.TryAdmittedStore(out root, out admitted) || admitted == null ||
                    admitted.CampaignId != binding.CampaignId ||
                    !hostSource.TryReadBinding(out CampaignRecordsBinding verified) ||
                    !binding.SameWorld(verified) || !CampaignRecordsBinder.IsBoundTo(verified) ||
                    !HostSource.TryAdmittedStore(out string verifiedRoot,
                        out CampaignRevisionReference verifiedHead,
                        out CampaignOperationBinding verifiedBinding) ||
                    !string.Equals(root, verifiedRoot, StringComparison.Ordinal) ||
                    !admitted.Equals(verifiedHead) || verifiedBinding == null ||
                    !verifiedBinding.IsPassiveCurrent())
                {
                    root = null;
                    admitted = null;
                    return false;
                }
                currentBinding = verifiedBinding;
                return true;
            }
        }

        internal static void Install()
        {
            CampaignRecordsBinder.Log = message => CoopMod.Logger.LogInfo(message);
            CampaignRecordsBinder.SetSource(hostSource);
            if (installed) return;
            // Phase D d-save1b2: the host's collect, part move and placement writes go through the protective ledger
            // before their effect. Each hook refuses while the campaign is not bound (fail closed).
            CombatSync.BindDropCollectReceipt(CampaignProtectiveHooks.DropCollectRecorded);
            CombatSync.BindDropPartialReceipt(CampaignProtectiveHooks.DropPartialCanRecord, CampaignProtectiveHooks.DropPartialRecorded);
            CombatSync.BindDropReservationReceipts(CampaignProtectiveHooks.DropReservationRecorded,
                CampaignProtectiveHooks.DropReleaseRecorded, CampaignProtectiveHooks.DropRowRead,
                CampaignProtectiveHooks.OpenReservations);
            CombatSync.BindMemberAwardReceipts(MemberAwardHooks.Write, MemberAwardHooks.Remove, MemberAwardHooks.Held,
                MemberAwardHooks.List, MemberAwardHooks.ForgetOtherSessions, MemberAwardHooks.BindingIdentity);
            CraftSync.BindAutopsyPartReceipts(CampaignProtectiveHooks.CraftRunningRecorded,
                CampaignProtectiveHooks.CraftAppliedRecorded, CampaignProtectiveHooks.CraftAbandonedRecorded);
            SpawnSync.BindBuildingPlacementReceipts(CampaignProtectiveHooks.PlacementReservedRecorded,
                CampaignProtectiveHooks.PlacementPlacedRecorded, CampaignProtectiveHooks.PlacementRefusedRecorded,
                CampaignProtectiveHooks.PlacementReleasedRecorded);
            installed = true;
        }

        private sealed class HostSource : ICampaignRecordsIdleHostSource, ICampaignProtectiveLoadCutSource
        {
            private sealed class VerifiedReceiptBinding
            {
                internal SteamP2PManager Transport;
                internal ActorOperationSessionBinding Session;
                internal ulong WorldGeneration;
                internal MainGame Game;
                internal object Save;
                internal SaveSlotData Slot;
                internal CheckpointNativeMaterializationReadReceipt Receipt;
                internal CampaignRecordsBinding Binding;
                internal CampaignOperationBinding CampaignBinding;
                internal CampaignRevisionReference AdmittedHead;
            }

            private VerifiedReceiptBinding verifiedReceiptBinding;

            public bool TryReadBinding(out CampaignRecordsBinding binding)
            {
                binding = null;
                if (!TryCurrent(out SteamP2PManager transport, out MainGame game,
                        out ActorOperationSessionBinding session,
                        out ulong worldGeneration, out CheckpointNativeMaterializationReadReceipt receipt))
                {
                    verifiedReceiptBinding = null;
                    return false;
                }
                if (receipt.CampaignId == Guid.Empty)
                {
                    verifiedReceiptBinding = null;
                    return false;
                }
                binding = new CampaignRecordsBinding(receipt.CampaignId, session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId, session.Epoch, worldGeneration);
                VerifiedReceiptBinding prior = verifiedReceiptBinding;
                var current = new VerifiedReceiptBinding
                {
                    Transport = transport,
                    Session = session,
                    WorldGeneration = worldGeneration,
                    Game = game,
                    Save = game.save,
                    Slot = game.save_slot,
                    Receipt = receipt,
                    Binding = binding
                };
                if (prior != null && ReferenceEquals(prior.Receipt, receipt) &&
                    prior.CampaignBinding != null && prior.AdmittedHead != null)
                {
                    current.CampaignBinding = prior.CampaignBinding;
                    current.AdmittedHead = prior.AdmittedHead;
                }
                verifiedReceiptBinding = current;
                return true;
            }

            public bool IsCurrentBindingWithoutStorageRead(CampaignRecordsBinding binding)
            {
                VerifiedReceiptBinding verified = verifiedReceiptBinding;
                if (verified == null || binding == null || !verified.Binding.SameWorld(binding))
                {
                    verifiedReceiptBinding = null;
                    return false;
                }
                try
                {
                    SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                    ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
                    MainGame game = MainGame.me;
                    SaveSlotData slot = game?.save_slot;
                    if (!MainGame.game_started || !ReferenceEquals(transport, verified.Transport) ||
                        !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                        !ReferenceEquals(session, verified.Session) || session == null ||
                        session.Role != ActorOperationSessionRole.Host || session.LocalActorSteamId == 0UL ||
                        session.LocalActorSteamId != session.HostSteamId || session.LobbyId != binding.LobbyId ||
                        session.LocalActorSteamId != binding.LocalActorSteamId ||
                        session.HostSteamId != binding.HostSteamId || session.Epoch != binding.Epoch ||
                        transport.ActiveWorldGenerationId != verified.WorldGeneration ||
                        verified.WorldGeneration != binding.WorldGenerationId ||
                        !ReferenceEquals(game, verified.Game) || game == null ||
                        !ReferenceEquals(game.save, verified.Save) || !ReferenceEquals(slot, verified.Slot) || slot == null ||
                        !string.Equals(slot.filename_no_extension, verified.Receipt.Basename, StringComparison.Ordinal) ||
                        SteamP2PManager.ClassifyCheckpointSlot(slot.filename_no_extension) !=
                            SteamP2PManager.CheckpointSlotMarker.Modern ||
                        !SteamP2PManager.TryGetCheckpointCampaignId(slot.filename_no_extension,
                            out Guid campaignId) || campaignId != binding.CampaignId ||
                        verified.Receipt.CampaignId != binding.CampaignId || verified.Receipt.Record == null ||
                        !CheckpointNativeMaterializationPatches.IsSameDiscoveredReceiptForSlot(
                            slot, verified.Receipt))
                    {
                        verifiedReceiptBinding = null;
                        return false;
                    }
                    return ReferenceEquals(verifiedReceiptBinding, verified);
                }
                catch (Exception)
                {
                    verifiedReceiptBinding = null;
                    return false;
                }
            }

            internal bool TryReadAdmittedHeadRevisionFromExactPointer(out ulong revision)
            {
                revision = 0UL;
                VerifiedReceiptBinding verified = verifiedReceiptBinding;
                if (verified == null || verified.CampaignBinding == null ||
                    verified.AdmittedHead == null ||
                    verified.AdmittedHead.CampaignId != verified.Binding.CampaignId ||
                    !IsCurrentBindingWithoutStorageRead(verified.Binding) ||
                    !verified.CampaignBinding.IsPassiveCurrent()) return false;

                CheckpointNativeMaterializationReadReceipt receipt = verified.Receipt;
                if (!ActiveCampaignSelectionStore.IsExactCurrentHeadPointer(
                        receipt.CatalogRoot, receipt.CampaignId, receipt.SelectionGeneration,
                        receipt.StoreId, verified.AdmittedHead)) return false;

                // The pointer proof can invoke storage adapters; retain the exact
                // session, world, receipt and campaign enrollment on both sides.
                if (!ReferenceEquals(verifiedReceiptBinding, verified) ||
                    !IsCurrentBindingWithoutStorageRead(verified.Binding) ||
                    !verified.CampaignBinding.IsPassiveCurrent() ||
                    !ReferenceEquals(verifiedReceiptBinding, verified)) return false;
                revision = verified.AdmittedHead.Revision;
                return revision != 0UL;
            }

            internal void RememberVerifiedAdmittedHead(CampaignOperationBinding campaignBinding,
                CampaignRevisionReference admittedHead)
            {
                VerifiedReceiptBinding verified = verifiedReceiptBinding;
                if (verified == null || campaignBinding == null || admittedHead == null ||
                    admittedHead.CampaignId != verified.Binding.CampaignId ||
                    !campaignBinding.AdmittedHead.Equals(admittedHead) ||
                    !campaignBinding.IsPassiveCurrent() ||
                    !IsCurrentBindingWithoutStorageRead(verified.Binding) ||
                    !ReferenceEquals(verifiedReceiptBinding, verified))
                {
                    if (verified != null)
                    {
                        verified.CampaignBinding = null;
                        verified.AdmittedHead = null;
                    }
                    return;
                }
                verified.CampaignBinding = campaignBinding;
                verified.AdmittedHead = admittedHead;
            }

            /// <summary>
            /// The current authenticated host world: session and world generation only, with no save slot, receipt or
            /// campaign. Its campaign is empty; it names the world a no-store in-memory ledger is tied to.
            /// </summary>
            public bool TryReadHostWorld(out CampaignRecordsBinding world)
            {
                world = null;
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
                ulong worldGeneration = transport?.ActiveWorldGenerationId ?? 0UL;
                if (transport == null || session == null || session.Role != ActorOperationSessionRole.Host ||
                    session.LocalActorSteamId == 0UL || session.LocalActorSteamId != session.HostSteamId ||
                    worldGeneration == 0UL || !transport.IsCurrentWorldEntryAdmissionSession(session) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, session)) return false;
                world = new CampaignRecordsBinding(Guid.Empty, session.LobbyId, session.LocalActorSteamId,
                    session.HostSteamId, session.Epoch, worldGeneration);
                return true;
            }

            public bool TryReadHead(CampaignRecordsBinding binding, out CampaignRecords head, out string failure)
                => TryReadProtectiveLoadCut(binding, out head, out _, out failure);

            public bool TryReadProtectiveLoadCut(CampaignRecordsBinding binding, out CampaignRecords head,
                out CampaignProtectiveAppendCursor cursor, out string failure)
            {
                head = null;
                cursor = null;
                failure = "no admitted head";
                if (binding == null || !TryCurrent(out SteamP2PManager transport, out _,
                        out ActorOperationSessionBinding session, out ulong worldGeneration,
                        out CheckpointNativeMaterializationReadReceipt receipt) ||
                    receipt.CampaignId != binding.CampaignId ||
                    !Matches(binding, session, worldGeneration)) return false;
                if (ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(transport, session,
                        out CampaignOperationBinding campaignBinding) != CampaignOperationBindingStatus.Bound ||
                    campaignBinding?.AdmittedHead == null ||
                    campaignBinding.AdmittedHead.CampaignId != receipt.CampaignId) return false;
                string root = CheckpointReplicaInstallStore.StoreRootPath(receipt.CatalogRoot, receipt.StoreId);
                CampaignRevisionReference expectedHead = campaignBinding.AdmittedHead;
                CampaignOperationBinding currentBinding = null;
                if (!CampaignGrantAppendStore.TryReadProtectiveCut(root, expectedHead, out head,
                        out cursor, out CampaignGrantAppendFailure reason) || head == null || cursor == null ||
                    head.CampaignId != receipt.CampaignId || !cursor.ParentHead.Equals(expectedHead) ||
                    !IsCurrentBinding(transport, session, worldGeneration, receipt) ||
                    ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(transport, session,
                        out currentBinding) != CampaignOperationBindingStatus.Bound ||
                    currentBinding?.AdmittedHead == null || !expectedHead.Equals(currentBinding.AdmittedHead) ||
                    !ReferenceEquals(campaignBinding.Enrollment, currentBinding.Enrollment) ||
                    !currentBinding.IsPassiveCurrent())
                {
                    failure = reason == CampaignGrantAppendFailure.None
                        ? "the admitted head changed while reading protective records"
                        : reason.ToString();
                    head = null;
                    cursor = null;
                    return false;
                }
                hostSource.RememberVerifiedAdmittedHead(currentBinding, expectedHead);
                return true;
            }

            public bool IsProtectiveLoadCutCurrent(CampaignRecordsBinding binding,
                CampaignProtectiveAppendCursor cursor)
            {
                if (binding == null || cursor == null || cursor.ParentHead == null ||
                    cursor.ParentHead.CampaignId != binding.CampaignId ||
                    !TryCurrent(out SteamP2PManager transport, out _,
                        out ActorOperationSessionBinding session, out ulong worldGeneration,
                        out CheckpointNativeMaterializationReadReceipt receipt) ||
                    receipt.CampaignId != binding.CampaignId || !Matches(binding, session, worldGeneration)) return false;
                return ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(transport, session,
                        out CampaignOperationBinding campaignBinding) == CampaignOperationBindingStatus.Bound &&
                    campaignBinding?.AdmittedHead != null && cursor.ParentHead.Equals(campaignBinding.AdmittedHead) &&
                    IsCurrentBinding(transport, session, worldGeneration, receipt);
            }

            public bool TryBindWorldForRecords(CampaignRecordsBinding binding, out ulong nextRemovalRevision)
            {
                nextRemovalRevision = 0UL;
                if (binding == null || !TryCurrent(out SteamP2PManager transport, out _,
                        out ActorOperationSessionBinding session, out ulong worldGeneration,
                        out CheckpointNativeMaterializationReadReceipt receipt) ||
                    receipt.CampaignId != binding.CampaignId ||
                    !Matches(binding, session, worldGeneration)) return false;
                WGOStateSync sync = WGOStateSync.Instance;
                GameTimeSync clock = GameTimeSync.Instance;
                CombatSync combat = CombatSync.Instance;
                HostCommandComposition composition = HostCommandComposition.Current;
                if (sync == null || clock == null || combat == null ||
                    composition == null || !composition.IsCurrentFor(session) ||
                    !sync.TryPrepareCampaignRecordsRestore() ||
                    !sync.TryBindHostWorldForCampaignRecords(out nextRemovalRevision)) return false;
                if (!clock.TryPrepareCampaignRecordsRestore(binding) ||
                    !combat.TryPrepareCampaignRecordsRestore()) return false;
                return IsCurrentBinding(transport, session, worldGeneration, receipt);
            }

            public bool TryPrepareRestore(CampaignRecordsBinding binding)
            {
                if (binding == null || !TryCurrent(out SteamP2PManager transport, out _,
                        out ActorOperationSessionBinding session, out ulong worldGeneration,
                        out CheckpointNativeMaterializationReadReceipt receipt) ||
                    receipt.CampaignId != binding.CampaignId || !Matches(binding, session, worldGeneration)) return false;
                return IsCurrentBinding(transport, session, worldGeneration, receipt);
            }

            public bool TryRestoreRemovals(IReadOnlyList<KeyValuePair<string, ulong>> ascendingRevision,
                bool truncated, ulong truncatedBefore)
            {
                WGOStateSync sync = WGOStateSync.Instance;
                return sync != null && sync.TryRestoreDurableRemovals(ascendingRevision, truncated, truncatedBefore);
            }

            public bool TryRestoreDeaths(IReadOnlyList<AppliedDeathRecord> keys)
            {
                PlayerDeathLedger ledger = HostCommandComposition.Current?.Deaths;
                return ledger != null && ledger.TryRestoreApplied(keys);
            }

            public bool TryRestoreWatermark(int watermark, IReadOnlyList<int> partialDays)
            {
                AuthoritativeClockCatchUp clock = GameTimeSync.Instance?.CatchUpForRecords;
                return clock != null && clock.TryRestoreDailyWatermark(watermark, partialDays);
            }

            public bool TryRestoreCollectedDrops(IReadOnlyList<string> dropIds)
            {
                CombatSync combat = CombatSync.Instance;
                return combat != null && combat.TryRestoreDurableCollectedDrops(dropIds);
            }

            public bool TryRestoreReservedDrops(IReadOnlyList<CampaignDropReceipt> reservations)
            {
                CombatSync combat = CombatSync.Instance;
                if (combat == null || reservations == null) return false;
                var rows = new List<DropReservationRow>(reservations.Count);
                foreach (CampaignDropReceipt row in reservations)
                    rows.Add(new DropReservationRow(row.DropId, row.WinnerSteamId, row.ItemId, row.ItemValue));
                return combat.TryRestoreDurableReservations(rows);
            }

            public bool TryRestorePartialDrops(IReadOnlyList<DropPartialRow> rows)
            {
                CombatSync combat = CombatSync.Instance;
                return combat != null && combat.TryRestorePartialDrops(rows);
            }

            public ICampaignProtectiveAppender ProtectiveAppender => HostAppender.Instance;

            public bool TryCopyRemovals(List<KeyValuePair<string, ulong>> into, out bool truncated, out ulong truncatedBefore)
            {
                truncated = false;
                truncatedBefore = 0UL;
                WGOStateSync sync = WGOStateSync.Instance;
                if (sync == null) return false;
                into.Clear();
                into.AddRange(sync.CopyDurableRemovals());
                truncated = sync.DurableRemovalsTruncated;
                truncatedBefore = sync.DurableRemovalsTruncatedBefore;
                return true;
            }

            public bool TryCopyDeaths(List<AppliedDeathRecord> into)
            {
                PlayerDeathLedger ledger = HostCommandComposition.Current?.Deaths;
                if (ledger == null) return false;
                ledger.CopyApplied(into);
                return true;
            }

            public bool TryCopyWatermark(out int watermark, List<int> partialDays)
            {
                watermark = 0;
                AuthoritativeClockCatchUp clock = GameTimeSync.Instance?.CatchUpForRecords;
                return clock != null && clock.TryCopyDailyWatermark(out watermark, partialDays);
            }

            public bool MembersAdmitted
            {
                get
                {
                    SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                    return transport != null && transport.CopyCompletedLobbyPeerAdmissions().Length > 0;
                }
            }

            public bool MembersInLiveWorld
            {
                get
                {
                    SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                    ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
                    return MainGame.game_started && transport != null && session?.Role == ActorOperationSessionRole.Host &&
                        transport.HasPeersEnteredCurrentWorld(session);
                }
            }

            public bool TryForceFullWorldSnapshot()
            {
                WGOStateSync sync = WGOStateSync.Instance;
                if (sync == null) return false;
                sync.SendLocalSnapshot(force: true);
                return true;
            }

            // The admitted head of the host's session and the store root that holds it.
            internal static bool TryAdmittedStore(out string root, out CampaignRevisionReference admitted)
                => TryAdmittedStore(out root, out admitted, out _);

            internal static bool TryAdmittedStore(out string root, out CampaignRevisionReference admitted,
                out CampaignOperationBinding campaignBinding)
            {
                root = null;
                admitted = null;
                campaignBinding = null;
                if (!TryCurrent(out SteamP2PManager transport, out _, out ActorOperationSessionBinding session,
                        out ulong worldGeneration, out CheckpointNativeMaterializationReadReceipt receipt))
                    return false;
                if (ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(transport, session,
                        out CampaignOperationBinding binding) != CampaignOperationBindingStatus.Bound ||
                    binding?.AdmittedHead == null || binding.AdmittedHead.CampaignId != receipt.CampaignId ||
                    !IsCurrentBinding(transport, session, worldGeneration, receipt) ||
                    !binding.IsPassiveCurrent()) return false;
                root = CheckpointReplicaInstallStore.StoreRootPath(receipt.CatalogRoot, receipt.StoreId);
                admitted = binding.AdmittedHead;
                campaignBinding = binding;
                return true;
            }

            // The host's session of a campaign game: the transport, the game and the receipt of its save slot.
            private static bool TryCurrent(out SteamP2PManager transport, out MainGame game,
                out ActorOperationSessionBinding session, out ulong worldGeneration,
                out CheckpointNativeMaterializationReadReceipt receipt)
            {
                if (!TryCurrentCore(out transport, out game, out session, out worldGeneration, out receipt))
                {
                    hostSource.verifiedReceiptBinding = null;
                    return false;
                }
                return true;
            }

            private static bool TryCurrentCore(out SteamP2PManager transport, out MainGame game,
                out ActorOperationSessionBinding session, out ulong worldGeneration,
                out CheckpointNativeMaterializationReadReceipt receipt)
            {
                transport = SteamP2PManager.ExistingInstance;
                game = MainGame.me;
                session = transport?.WorldEntryAdmissionSession;
                worldGeneration = transport?.ActiveWorldGenerationId ?? 0UL;
                receipt = null;
                if (transport == null || session == null || session.Role != ActorOperationSessionRole.Host ||
                    session.LocalActorSteamId == 0UL || session.LocalActorSteamId != session.HostSteamId ||
                    worldGeneration == 0UL || !transport.IsCurrentWorldEntryAdmissionSession(session) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, session) || game == null ||
                    game.save_slot == null || string.IsNullOrWhiteSpace(game.save_slot.filename_no_extension) ||
                    SteamP2PManager.ClassifyCheckpointSlot(game.save_slot.filename_no_extension) !=
                        SteamP2PManager.CheckpointSlotMarker.Modern ||
                    !SteamP2PManager.TryGetCheckpointCampaignId(game.save_slot.filename_no_extension,
                        out Guid expectedCampaignId)) return false;
                SaveSlotData slot = game.save_slot;
                if (!CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(slot,
                        PlatformSpecific.GetSaveFolder(), out receipt) || receipt == null || receipt.Record == null ||
                    receipt.CampaignId != expectedCampaignId ||
                    !IsCurrentBinding(transport, session, worldGeneration, receipt) ||
                    !ReferenceEquals(game.save_slot, slot)) return false;
                return true;
            }

            private static bool Matches(CampaignRecordsBinding binding,
                ActorOperationSessionBinding session, ulong worldGeneration) =>
                binding != null && session != null && binding.LobbyId == session.LobbyId &&
                binding.LocalActorSteamId == session.LocalActorSteamId &&
                binding.HostSteamId == session.HostSteamId && binding.Epoch == session.Epoch &&
                binding.WorldGenerationId == worldGeneration;

            private static bool IsCurrentBinding(SteamP2PManager transport,
                ActorOperationSessionBinding session, ulong worldGeneration,
                CheckpointNativeMaterializationReadReceipt receipt)
            {
                MainGame game = MainGame.me;
                SaveSlotData slot = game?.save_slot;
                if (transport == null || !ReferenceEquals(SteamP2PManager.ExistingInstance, transport) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                    transport.ActiveWorldGenerationId != worldGeneration || worldGeneration == 0UL ||
                    !transport.IsCurrentWorldEntryAdmissionSession(session) || game == null || slot == null)
                {
                    hostSource.verifiedReceiptBinding = null;
                    return false;
                }
                if (!CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(slot,
                        PlatformSpecific.GetSaveFolder(), out CheckpointNativeMaterializationReadReceipt current))
                {
                    hostSource.verifiedReceiptBinding = null;
                    return false;
                }
                bool isCurrent = ReferenceEquals(current, receipt) && current.CampaignId == receipt.CampaignId;
                if (!isCurrent) hostSource.verifiedReceiptBinding = null;
                return isCurrent;
            }
        }
    }

    /// <summary>
    /// The call-site hooks of the host's protective writes (d-save1b2). Outside a campaign host (single-player,
    /// offline, a member) a hook allows the effect and writes nothing, as before. On the campaign host a hook
    /// refuses unless the protective ledger is bound and the append is durable.
    /// </summary>
    internal static class CampaignProtectiveHooks
    {
        private static bool IsCampaignHost()
        {
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            return session != null && session.Role == ActorOperationSessionRole.Host &&
                session.LocalActorSteamId != 0UL && session.LocalActorSteamId == session.HostSteamId;
        }

        internal static bool DropCollectRecorded(string dropId, uint ordinal, ulong winnerSteamId) =>
            !IsCampaignHost() || CampaignProtectiveRecords.TryRecordDropCollect(dropId, ordinal, winnerSteamId);

        // d-wgo7b. The partial receipt of one partial collect: the read-only check, then the write. The campaign host only, and
        // fail closed.
        internal static bool DropPartialCanRecord(string rowKey, string dropId, uint ordinal, ulong winnerSteamId, string itemId,
            int count, int remaining, ulong attempt) =>
            IsCampaignHost() && CampaignProtectiveRecords.CanRecordDropPartial(rowKey, dropId, ordinal, winnerSteamId, itemId,
                count, remaining, attempt);

        internal static bool DropPartialRecorded(string rowKey, string dropId, uint ordinal, ulong winnerSteamId, string itemId,
            int count, int remaining, ulong attempt) =>
            IsCampaignHost() && CampaignProtectiveRecords.TryRecordDropPartial(rowKey, dropId, ordinal, winnerSteamId, itemId,
                count, remaining, attempt);

        // Phase D d-drop3. A reservation and its release are written by the campaign host only, and fail closed: a grant
        // the host cannot record is never answered.
        internal static bool DropReservationRecorded(string dropId, uint ordinal, ulong winnerSteamId, string itemId,
            int itemValue) =>
            IsCampaignHost() && CampaignProtectiveRecords.TryRecordDropReservation(dropId, ordinal, winnerSteamId, itemId, itemValue);

        internal static bool DropReleaseRecorded(string dropId, ulong winnerSteamId) =>
            IsCampaignHost() && CampaignProtectiveRecords.TryRecordDropRelease(dropId, winnerSteamId);

        // The open reservation rows the host carries at a member's bind (orchestrator note DO); none off the campaign host.
        internal static List<DropReservationRow> OpenReservations()
        {
            var rows = new List<DropReservationRow>();
            if (!IsCampaignHost()) return rows;
            foreach (CampaignDropReceipt row in CampaignProtectiveRecords.ReservedDrops())
                rows.Add(new DropReservationRow(row.DropId, row.WinnerSteamId, row.ItemId, row.ItemValue));
            return rows;
        }

        internal static DropRowFacts DropRowRead(string dropId)
        {
            bool judged = CampaignProtectiveRecords.TryReadDropRow(dropId, out byte state, out ulong winner, out ulong attempt, out int count);
            return new DropRowFacts(judged, state, winner, attempt, count);
        }

        internal static bool CraftRunningRecorded(ulong jobId, byte[] partDigest, ulong bodyUniqueId) =>
            !IsCampaignHost() || CampaignProtectiveRecords.TryRecordCraftRunning(jobId, partDigest, bodyUniqueId);

        internal static bool CraftAppliedRecorded(ulong jobId, byte[] partDigest, ulong bodyUniqueId) =>
            !IsCampaignHost() || CampaignProtectiveRecords.TryRecordCraftApplied(jobId, partDigest, bodyUniqueId);

        internal static bool CraftAbandonedRecorded(ulong jobId, byte[] partDigest, ulong bodyUniqueId) =>
            !IsCampaignHost() || CampaignProtectiveRecords.TryRecordCraftAbandoned(jobId, partDigest, bodyUniqueId);

        internal static bool PlacementReservedRecorded(ulong builderSteamId, ulong operationId) =>
            !IsCampaignHost() || CampaignProtectiveRecords.TryRecordPlacementReserved(builderSteamId, operationId);

        internal static bool PlacementPlacedRecorded(ulong builderSteamId, ulong operationId, string objectId) =>
            !IsCampaignHost() || CampaignProtectiveRecords.TryRecordPlacementPlaced(builderSteamId, operationId, objectId);

        internal static bool PlacementRefusedRecorded(ulong builderSteamId, ulong operationId, ushort code) =>
            !IsCampaignHost() || CampaignProtectiveRecords.TryRecordPlacementRefused(builderSteamId, operationId, code);

        internal static bool PlacementReleasedRecorded(ulong builderSteamId, ulong operationId) =>
            !IsCampaignHost() || CampaignProtectiveRecords.TryRecordPlacementRefused(builderSteamId, operationId,
                CampaignProtectiveRecords.ReleasedUnpaidCode);
    }

    /// <summary>
    /// Phase D d-drop3. The member's applied-award receipts. Each write is refused while no store is bound, so an award is
    /// never applied without its receipt. P2A-S30: the store is the campaign's machine-local store for a typed campaign and
    /// an in-memory store of the session for a world with no typed campaign (<see cref="MemberLocalStateGlue.TryGetAwardStore"/>),
    /// and every receipt carries the epoch of the host session it was written in. Only the current session's receipts are
    /// ever listed or found, so a receipt of an earlier session is never matched against a new claim.
    /// </summary>
    internal static class MemberAwardHooks
    {
        internal static bool Write(string dropId, ulong attempt, string itemId, int value) =>
            MemberLocalStateGlue.TryGetAwardStore(out MemberLocalStateStore store, out ulong epoch) &&
            store.TryAddAward(new MemberAppliedAwardEntry(dropId, attempt, itemId, value, epoch), out _);

        internal static bool Remove(string dropId, ulong attempt) =>
            MemberLocalStateGlue.TryGetAwardStore(out MemberLocalStateStore store, out _) &&
            store.TryRemoveAward(dropId, attempt, out _);

        internal static bool Held(string dropId, ulong attempt) =>
            MemberLocalStateGlue.TryGetAwardStore(out MemberLocalStateStore store, out ulong epoch) &&
            store.HasAward(dropId, attempt, epoch);

        internal static List<MemberAwardReceipt> List()
        {
            MemberLocalStateStore store = null;
            ulong epoch = 0UL;
            return MemberAwardListReader.Read(
                () => MemberLocalStateGlue.TryGetAwardStore(out store, out epoch),
                () => CopyAwardReceipts(store, epoch));
        }

        private static IEnumerable<MemberAwardReceipt> CopyAwardReceipts(MemberLocalStateStore store, ulong epoch)
        {
            if (store == null) return null;
            var rows = new List<MemberAwardReceipt>();
            foreach (MemberAppliedAwardEntry entry in store.CopyAwards(epoch))
                rows.Add(new MemberAwardReceipt(entry.DropId, entry.Attempt, entry.ItemId, entry.Value));
            return rows;
        }

        // This cheap identity only detects a rebind. Listing remains a full current-head/actor/session validation.
        internal static object BindingIdentity(ActorOperationSessionBinding session) =>
            MemberLocalStateGlue.GetAwardBindingIdentity(session);

        // Forgets the receipts of every other host session once this session is bound: nothing can settle them.
        internal static bool ForgetOtherSessions() =>
            MemberLocalStateGlue.TryGetAwardStore(out MemberLocalStateStore store, out ulong epoch) &&
            store.TryForgetAwardsOutsideSession(epoch, out _);
    }
}
