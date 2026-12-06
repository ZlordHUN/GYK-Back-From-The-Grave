using System;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum TechBaselineApplyResult { Rejected, Applied, Stale }

    public partial class TechSync
    {
        internal const int MaxLegacyEventBytes = 16 * 1024;
        private const float SnapshotIntervalSeconds = 5f;
        private const float SnapshotRetrySeconds = 1f;
        // These cursors belong to the application epoch, not SyncBehaviour's
        // reset-on-enable transport sequence. Same-epoch toggles retain them.
        private ActorOperationSessionBinding snapshotBinding;
        private ulong lastSentSnapshot;
        private ulong lastAppliedSnapshot;
        private bool snapshotDirty;
        private bool sendingSnapshot;
        private bool applyingSnapshot;
        private float nextSnapshotAt;
        private float retrySnapshotAt;
        private float nextSnapshotWarningAt;
        private bool timerOmissionLogged;

        private void ResetSnapshotSchedule()
        {
            snapshotDirty = true;
            nextSnapshotAt = 0f;
            retrySnapshotAt = 0f;
        }

        public void MarkDirty()
        {
            if (IsSyncEnabled && IsOnline && IsHost) snapshotDirty = true;
        }

        private void LateUpdate()
        {
            PumpFishingRecipeUnlocks();
            PumpObservedTechUnlocks();
            SendLocalSnapshot(force: false);
        }

        public void SendLocalSnapshot(bool force)
        {
            if (!IsSyncEnabled || !IsOnline || !IsHost || !MainGame.game_started ||
                sendingSnapshot || GlobalRemoteApplyActive) return;
            float now = Time.realtimeSinceStartup;
            if (now < retrySnapshotAt || (!force && !snapshotDirty && now < nextSnapshotAt)) return;
            sendingSnapshot = true;
            snapshotDirty = false;
            retrySnapshotAt = now + SnapshotRetrySeconds;
            nextSnapshotAt = now;
            try
            {
                if (!TryGetSnapshotSession(ActorOperationSessionRole.Host, out var binding)) return;
                EnsureSnapshotBinding(binding);
                GameSave save = MainGame.me?.save;
                if (lastSentSnapshot == ulong.MaxValue)
                {
                    WarnSnapshot("Technology snapshot sequence exhausted for this application session.");
                    return;
                }
                if (!TechSnapshotState.TryCapture(save, out var capture, out string error))
                {
                    WarnSnapshot("Refused technology capture: " + error);
                    return;
                }
                if (!TechSnapshotState.TryEncodeCapture(
                        binding.LobbyId, binding.HostSteamId, binding.Epoch, lastSentSnapshot + 1,
                        capture, out byte[] payload, out bool timersOmitted))
                {
                    WarnSnapshot("Refused invalid or oversized technology state; no truncated snapshot was sent.");
                    return;
                }
                if (timersOmitted)
                    LogTimerOmissionOnce();
                if (!IsCurrentSnapshotSession(binding) || !SameSnapshotSession(snapshotBinding, binding) ||
                    !capture.IsStillCurrent(MainGame.me?.save) ||
                    !TechSnapshotCodec.EnsureWireFieldCoverage()) return;

                // Reserve before transport callbacks; failed delivery must never
                // reuse a sequence for different bytes. Periodic full refreshes
                // recover missed packets and same-count list replacements.
                lastSentSnapshot++;
                bool sent = SteamP2PManager.Instance?.BroadcastTechSync(payload) == true;
                if (sent && IsCurrentSnapshotSession(binding) &&
                    SameSnapshotSession(snapshotBinding, binding) && capture.IsStillCurrent(MainGame.me?.save))
                {
                    nextSnapshotAt = now + SnapshotIntervalSeconds;
                    retrySnapshotAt = 0f;
                }
            }
            catch (Exception ex) { WarnSnapshot("Could not capture technology snapshot: " + ex.Message); }
            finally { sendingSnapshot = false; }
        }

        internal bool CanReceiveSnapshotFrom(CSteamID sender)
            => TryGetSnapshotSender(sender, out _);

        internal bool CanReceiveLegacyEventFrom(CSteamID sender)
            => IsSyncEnabled && IsOnline && IsExpectedRemotePeer(sender);

        /// <summary>
        /// Whether the native timer table may advance on this peer. A member of a
        /// synchronized online session must not; the host, and every peer outside
        /// such a session, runs the native update unchanged.
        /// </summary>
        internal bool ShouldRunGameLogicsTimers()
            => GameLogicsFiringPolicy.ShouldRunTimers(IsOnline, IsSyncEnabled, IsHost);

        /// <summary>
        /// Capture one targeted offer without broadcasting. It shares the normal
        /// snapshot cursor, but not its periodic throttle; the caller owns retry
        /// of these immutable bytes and must not reuse their sequence for a recapture.
        /// </summary>
        internal bool TryCaptureReceiverBaseline(Func<bool> isStillReady, out byte[] payload)
        {
            payload = null;
            if (isStillReady == null || !IsStateReceiverReady || !IsOnline || !IsHost ||
                !MainGame.game_started || sendingSnapshot || GlobalRemoteApplyActive ||
                !TechSnapshotCodec.EnsureWireFieldCoverage()) return false;
            var target = new ReceiverBaselineTarget();
            sendingSnapshot = true;
            try
            {
                if (!TryGetSnapshotSession(ActorOperationSessionRole.Host, out var binding)) return false;
                EnsureSnapshotBinding(binding);
                if (!target.IsStillBound(this) || lastSentSnapshot == ulong.MaxValue ||
                    !TechSnapshotState.TryCapture(target.Save, out var capture, out _) ||
                    !TechSnapshotState.TryEncodeCapture(binding.LobbyId, binding.HostSteamId, binding.Epoch,
                        lastSentSnapshot + 1, capture, out var candidate, out bool baselineTimersOmitted) ||
                    !IsCurrentSnapshotSession(binding) || !isStillReady() ||
                    !IsReceiverBaselineBound(binding, target) || !capture.IsStillCurrent(target.Save) ||
                    !TechSnapshotCodec.EnsureWireFieldCoverage()) return false;
                // No callbacks after this reservation: even a later failed send
                // cannot assign these sequence bytes to different native state.
                lastSentSnapshot++;
                if (baselineTimersOmitted)
                    LogTimerOmissionOnce();
                payload = candidate;
                return true;
            }
            catch (Exception ex) { WarnSnapshot("Could not capture receiver technology baseline: " + ex.Message); return false; }
            finally { sendingSnapshot = false; }
        }

        internal TechBaselineApplyResult TryApplyReceiverBaseline(
            CSteamID sender, byte[] payload, Func<bool> isStillReady)
            => isStillReady == null ? TechBaselineApplyResult.Rejected : ApplySnapshot(sender, payload, isStillReady);

        private sealed class ReceiverBaselineTarget
        {
            private readonly MainGame game = MainGame.me;
            public readonly GameSave Save = MainGame.me?.save;
            private readonly WorldGameObject player = MainGame.me?.player;
            private readonly Item item = MainGame.me?.player?.data;
            private readonly GameLogics logics = MainGame.me?.save?.game_logics;
            private readonly SteamP2PManager transport = SteamP2PManager.Instance;

            public bool IsStillBound(TechSync sync) =>
                ReferenceEquals(Instance, sync) && sync.IsStateReceiverReady && sync.IsOnline &&
                MainGame.game_started && game != null && Save != null && player != null && item != null && logics != null &&
                ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, Save) &&
                ReferenceEquals(game.player, player) && ReferenceEquals(player.data, item) &&
                ReferenceEquals(Save.game_logics, logics) && transport != null &&
                ReferenceEquals(SteamP2PManager.Instance, transport);
        }

        // Passive final checks follow the caller's readiness callback. Never
        // adopt a replacement save/session/receiver after that external boundary.
        private bool IsReceiverBaselineBound(ActorOperationSessionBinding binding, ReceiverBaselineTarget target) =>
            target.IsStillBound(this) && IsSyncEnabled &&
            IsHost == (binding.Role == ActorOperationSessionRole.Host) &&
            SameSnapshotSession(snapshotBinding, binding) &&
            ActorOperationSession.TryGetCurrent(binding.LobbyId, binding.LocalActorSteamId,
                binding.HostSteamId, out var current, out _) && SameSnapshotSession(current, binding);

        private bool TryGetSnapshotSender(CSteamID sender, out ActorOperationSessionBinding binding)
        {
            binding = null;
            return IsSyncEnabled && IsOnline && !IsHost &&
                TryGetSnapshotSession(ActorOperationSessionRole.Client, out binding) &&
                sender.m_SteamID == binding.HostSteamId && IsSnapshotLobbyMember(sender) &&
                IsSyncEnabled && IsOnline && !IsHost;
        }

        private void ReceiveSnapshot(CSteamID sender, byte[] payload)
            => ApplySnapshot(sender, payload, null);

        // Implemented where the character stat custody is compiled.
        partial void RebindCharacterCustodyAfterPerkReplacement();

        private TechBaselineApplyResult ApplySnapshot(CSteamID sender, byte[] payload, Func<bool> isStillReady)
        {
            if (applyingSnapshot || !TechSnapshotCodec.EnsureWireFieldCoverage()) return TechBaselineApplyResult.Rejected;
            var target = isStillReady == null ? null : new ReceiverBaselineTarget();
            applyingSnapshot = true;
            try
            {
                if (!TryGetSnapshotSender(sender, out var binding) ||
                    (target != null && !target.IsStillBound(this))) return TechBaselineApplyResult.Rejected;
                if (!TechSnapshotCodec.TryDecode(payload, binding.LobbyId, binding.HostSteamId,
                        binding.Epoch, out TechSnapshot snapshot)) return TechBaselineApplyResult.Rejected;
                EnsureSnapshotBinding(binding);
                if (snapshot.Sequence <= lastAppliedSnapshot)
                {
                    // A periodic snapshot can overtake an offer. This is only a
                    // request to recapture, never evidence this offer was applied.
                    if (target == null) return TechBaselineApplyResult.Rejected;
                    bool ready = isStillReady();
                    bool stillBound = IsReceiverBaselineBound(binding, target);
                    bool covered = TechSnapshotCodec.EnsureWireFieldCoverage();
                    return ready && stillBound && covered
                        ? TechBaselineApplyResult.Stale : TechBaselineApplyResult.Rejected;
                }
                GameSave save = MainGame.me?.save;
                if (!CampaignPerkDelta.TryCreate(save?.unlocked_perks,
                        snapshot.CopyStrings(TechSnapshotCodec.UnlockedPerks), out var delta, out string error))
                {
                    WarnSnapshot("Rejected technology perk transition: " + error);
                    return TechBaselineApplyResult.Rejected;
                }
                SnapshotCharacterTarget character = null;
                if (delta.HasMixedChange && !SnapshotCharacterTarget.TryCapture(save, binding.LocalActorSteamId,
                        out character))
                {
                    WarnSnapshot("Deferred technology snapshot: the admitted local character is not ready for perk reconciliation.");
                    return TechBaselineApplyResult.Rejected;
                }
                System.Collections.Generic.List<string> perksBeforeInstall = save?.unlocked_perks;
                if (!TechSnapshotState.TryInstallSnapshot(save, snapshot, character?.Item, () =>
                        (character == null || character.IsCurrent()) &&
                        TryGetSnapshotSender(sender, out var current) && SameSnapshotSession(current, binding) &&
                        SameSnapshotSession(snapshotBinding, binding) && ReferenceEquals(MainGame.me?.save, save) &&
                        snapshot.Sequence > lastAppliedSnapshot &&
                        (character == null || character.IsStillBound()) &&
                        (target == null || (isStillReady() && IsReceiverBaselineBound(binding, target) &&
                            (character == null || character.IsStillBound()))), out bool changed,
                        out int unknownTimerRows, out error))
                {
                    WarnSnapshot("Rejected technology snapshot before publication: " + error);
                    return TechBaselineApplyResult.Rejected;
                }
                if (unknownTimerRows > 0)
                    WarnSnapshot("Skipped " + unknownTimerRows + " native timer row(s) this peer does not hold.");
                // Publication contains no callbacks. Commit the cursor before UI
                // refresh so reentrant retries cannot repeat an accepted apply.
                lastAppliedSnapshot = snapshot.Sequence;
                if (!ReferenceEquals(save.unlocked_perks, perksBeforeInstall))
                    RebindCharacterCustodyAfterPerkReplacement();
                ConfirmObservedTechUnlocks(binding, save, snapshot);
                ConfirmFishingRecipeUnlocks(binding, save, snapshot);
                if (changed)
                {
                    try { ApplyRemote(RefreshTechDependentState); }
                    catch (Exception ex)
                    {
                        WarnSnapshot("Technology state was installed, but dependent refresh failed: " + ex.Message);
                    }
                }
                if (target != null)
                {
                    if (!TryGetSnapshotSender(sender, out var finalBinding) ||
                        !SameSnapshotSession(finalBinding, binding)) return TechBaselineApplyResult.Rejected;
                    bool ready = isStillReady();
                    bool stillBound = IsReceiverBaselineBound(binding, target);
                    bool currentSequence = snapshot.Sequence == lastAppliedSnapshot;
                    bool characterBound = character == null || character.IsStillBound();
                    // Keep this passive admission fence after the remaining
                    // native/property readers so they cannot revoke coverage.
                    bool covered = TechSnapshotCodec.EnsureWireFieldCoverage();
                    if (!ready || !stillBound || !currentSequence || !characterBound || !covered)
                        return TechBaselineApplyResult.Rejected;
                }
                return TechBaselineApplyResult.Applied;
            }
            catch (Exception ex) { WarnSnapshot("Rejected technology snapshot: " + ex.Message); return TechBaselineApplyResult.Rejected; }
            finally { applyingSnapshot = false; }
        }

        // The host's authenticated campaign membership authorizes the known
        // delta; the character handle only identifies its local installation
        // target. Never resolve a remote presentation proxy or borrow a save
        // inventory when a live mixed-resource target is unavailable.
        private sealed class SnapshotCharacterTarget
        {
            private static readonly FieldInfo InventoryField = typeof(GameSave).GetField("_inventory",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            private GameSave save;
            private SteamIdCharacterHandle handle;
            private CharacterHandleContinuation continuation;
            private WorldGameObject player;
            private GameRes resources;
            public Item Item { get; private set; }

            public static bool TryCapture(GameSave save, ulong actor, out SnapshotCharacterTarget target)
            {
                target = null;
                if (!MainGame.game_started || save == null || InventoryField == null ||
                    InventoryField.FieldType != typeof(Item) || InventoryField.IsStatic ||
                    !SteamIdCharacterResolver.TryResolveLocal(out var handle, out _) ||
                    handle.SteamId != actor ||
                    !SteamIdCharacterResolver.TryCapture(handle, out var continuation, out _) ||
                    !SteamIdCharacterResolver.TryResolveLocalWorldObject(handle, out var player, out _) ||
                    player?.data == null) return false;
                Item item = player.data;
                GameRes resources = item.GetParams();
                if (ReferenceEquals(resources, null)) return false;
                var candidate = new SnapshotCharacterTarget
                {
                    save = save, handle = handle, continuation = continuation,
                    player = player, Item = item, resources = resources
                };
                if (!candidate.IsCurrent()) return false;
                target = candidate;
                return true;
            }

            public bool IsCurrent()
                => SteamIdCharacterResolver.TryResolveLocal(out var current, out _) &&
                    ReferenceEquals(current, handle) &&
                    SteamIdCharacterResolver.TryResolveLocalWorldObject(handle, out var live, out _) &&
                    ReferenceEquals(live, player) && IsStillBound();

            // Passive continuation and object checks run again after the final
            // native lobby lookup, which can replace the account/save/actor.
            public bool IsStillBound()
                => MainGame.game_started && ReferenceEquals(MainGame.me?.save, save) &&
                    ReferenceEquals(InventoryField.GetValue(save), Item) &&
                    SteamIdCharacterResolver.TryResume(continuation, out var current, out _) &&
                    ReferenceEquals(current, handle) &&
                    ReferenceEquals(MainGame.me?.player, player) &&
                    ReferenceEquals(player.data, Item) && ReferenceEquals(Item.GetParams(), resources);
        }

        private void EnsureSnapshotBinding(ActorOperationSessionBinding binding)
        {
            if (SameSnapshotSession(snapshotBinding, binding)) return;
            snapshotBinding = binding;
            timerOmissionLogged = false;
            lastSentSnapshot = 0;
            lastAppliedSnapshot = 0;
        }

        private bool IsCurrentSnapshotSession(ActorOperationSessionBinding expected)
            => IsSyncEnabled && IsOnline && IsHost == (expected.Role == ActorOperationSessionRole.Host) &&
                TryGetSnapshotSession(expected.Role, out var current) && SameSnapshotSession(current, expected) &&
                IsSyncEnabled && IsOnline && IsHost == (expected.Role == ActorOperationSessionRole.Host);

        private static bool SameSnapshotSession(ActorOperationSessionBinding a, ActorOperationSessionBinding b)
            => a != null && b != null && a.LobbyId == b.LobbyId && a.HostSteamId == b.HostSteamId &&
                a.Epoch == b.Epoch && a.LocalActorSteamId == b.LocalActorSteamId && a.Role == b.Role;

        private static bool TryGetSnapshotSession(ActorOperationSessionRole role, out ActorOperationSessionBinding binding)
        {
            binding = null;
            if (!SteamManager.Initialized) return false;
            var lobby = SteamLobbyManager.Instance;
            CSteamID lobbyId = lobby?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobby?.IsInLobby != true || lobbyId == CSteamID.Nil) return false;
            CSteamID actor = SteamUser.GetSteamID();
            CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobbyId);
            // Native identity lookups are an external boundary. Do not combine
            // a pre-lookup account/lobby with post-lookup application state.
            if (!SteamManager.Initialized || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !lobby.IsInLobby || lobby.CurrentLobbyID != lobbyId || SteamUser.GetSteamID() != actor)
                return false;
            return ActorOperationSession.TryGetCurrent(lobbyId.m_SteamID, actor.m_SteamID,
                    owner.m_SteamID, out binding, out _) &&
                binding != null && binding.Epoch != 0 && binding.Role == role;
        }

        private static bool IsSnapshotLobbyMember(CSteamID sender)
        {
            CSteamID lobby = SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobby == CSteamID.Nil || sender == CSteamID.Nil) return false;
            int count = SteamMatchmaking.GetNumLobbyMembers(lobby);
            for (int i = 0; i < count; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i) == sender) return true;
            return false;
        }

        // The host's native timer rows were not sent: they exceed the slot bound
        // or the frame budget. The rest of the technology snapshot is still sent,
        // and a member changes no timer from the empty slot. Logged once per session.
        private void LogTimerOmissionOnce()
        {
            if (timerOmissionLogged) return;
            timerOmissionLogged = true;
            CoopMod.Logger.LogWarning(LogPrefix + " Native timer rows were not sent in the technology snapshot: they exceed the slot bound or the frame budget. The rest of the snapshot is sent.");
        }

        private void WarnSnapshot(string message)
        {
            if (Time.realtimeSinceStartup < nextSnapshotWarningAt) return;
            nextSnapshotWarningAt = Time.realtimeSinceStartup + SnapshotIntervalSeconds;
            CoopMod.Logger.LogWarning(LogPrefix + " " + (message.Length > 200 ? message.Substring(0, 200) : message));
        }
    }
}
