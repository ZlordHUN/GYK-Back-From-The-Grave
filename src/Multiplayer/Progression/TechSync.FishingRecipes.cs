using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class TechSync
    {
        private const int MaxPendingFishingRecipes = 64;
        private const float FishingRecipeRetrySeconds = 2f;
        private readonly List<PendingFishingRecipe> pendingFishingRecipes = new List<PendingFishingRecipe>();
        private object fishingRecipeGeneration = new object();
        private bool pumpingFishingRecipes, receivingFishingRecipe;
        private float nextFishingRecipePumpAt;
        private object restoredFishingRecipeGeneration;
        private float nextFishingRestoreAt;
        private object reconciledFishingRecipeSave;
        private int reconciledFishingRecipeCount = -1;
        internal object FishingRecipeSubscriptionToken => StateReceiverSubscriptionCycle;

        internal sealed class FishingRecipeTarget
        {
            internal readonly TechSync Sync;
            internal readonly ActorOperationSessionBinding Binding;
            internal readonly GameSave Save;
            internal readonly SteamP2PManager Transport;
            private readonly MainGame game;
            private readonly WorldGameObject player;
            private readonly Item playerItem;
            private readonly GameBalance balance;
            private readonly SteamLobbyManager lobby;
            private readonly object subscription, generation;

            internal FishingRecipeTarget(TechSync sync, ActorOperationSessionBinding binding)
            {
                Sync = sync; Binding = binding;
                game = MainGame.me; Save = game?.save; player = game?.player; playerItem = player?.data;
                balance = GameBalance.me;
                Transport = SteamP2PManager.Instance; lobby = SteamLobbyManager.Instance;
                subscription = sync.FishingRecipeSubscriptionToken; generation = sync.fishingRecipeGeneration;
            }

            internal bool IsCurrent() => Sync.IsCurrentSnapshotSession(Binding) && IsStillBound();

            // Passive checks AFTER any Steam/native callbacks; do not acquire a
            // replacement save, actor, subscription, or outbox lifetime mid-call.
            internal bool IsStillBound() => Binding != null &&
                ReferenceEquals(Instance, Sync) && Sync.IsStateReceiverReady && Sync.IsOnline &&
                Sync.IsHost == (Binding.Role == ActorOperationSessionRole.Host) &&
                MainGame.game_started && game != null && Save != null && player != null && playerItem != null &&
                Save.unlocked_crafts != null && balance != null && ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game.save, Save) && ReferenceEquals(game.player, player) &&
                ReferenceEquals(player.data, playerItem) &&
                ReferenceEquals(GameBalance.me, balance) && Transport != null &&
                ReferenceEquals(SteamP2PManager.Instance, Transport) && lobby != null &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby &&
                lobby.CurrentLobbyID.m_SteamID == Binding.LobbyId && subscription != null &&
                ReferenceEquals(Sync.FishingRecipeSubscriptionToken, subscription) &&
                ReferenceEquals(Sync.fishingRecipeGeneration, generation) &&
                ActorOperationSession.TryGetCurrent(Binding.LobbyId, Binding.LocalActorSteamId,
                    Binding.HostSteamId, out var current, out _) && SameSnapshotSession(Binding, current);
        }

        private sealed class PendingFishingRecipe
        {
            internal FishingRecipeTarget Target;
            internal string FishId;
            internal string CraftId;
            internal byte[] Payload;
            internal float NextAttempt;
        }

        private void ResetFishingRecipeUnlocks()
        {
            fishingRecipeGeneration = new object();
            pendingFishingRecipes.Clear();
            nextFishingRecipePumpAt = 0f;
            reconciledFishingRecipeSave = null;
            reconciledFishingRecipeCount = -1;
        }

        internal bool TryCaptureFishingRecipeTarget(out FishingRecipeTarget target)
        {
            target = null;
            if (!IsStateReceiverReady || !IsOnline || !MainGame.game_started ||
                applyingSnapshot || GlobalRemoteApplyActive) return false;
            // Capture roots before the callback-capable session lookup as well
            // as afterwards. A catch cannot adopt a new world during admission.
            var game = MainGame.me;
            var save = game?.save;
            var player = game?.player;
            var item = player?.data;
            var generation = fishingRecipeGeneration;
            var transport = SteamP2PManager.Instance;
            var subscription = FishingRecipeSubscriptionToken;
            var balance = GameBalance.me;
            var crafts = save?.unlocked_crafts;
            var known = save?.known_fishes;
            var role = IsHost ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client;
            if (!TryGetSnapshotSession(role, out var binding) || !ReferenceEquals(MainGame.me, game) ||
                !ReferenceEquals(game?.save, save) || !ReferenceEquals(game?.player, player) ||
                !ReferenceEquals(player?.data, item) || !ReferenceEquals(fishingRecipeGeneration, generation) ||
                !ReferenceEquals(GameBalance.me, balance) || !ReferenceEquals(save?.unlocked_crafts, crafts) ||
                !ReferenceEquals(save?.known_fishes, known) || applyingSnapshot || GlobalRemoteApplyActive ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(FishingRecipeSubscriptionToken, subscription)) return false;
            var candidate = new FishingRecipeTarget(this, binding);
            if (!candidate.IsStillBound()) return false;
            target = candidate;
            return true;
        }

        internal bool QueueFishingRecipeUnlock(FishingRecipeTarget target, string fishId, string craftId)
        {
            // Freeze the already-proven native writes without more external
            // callbacks. Steam routing is revalidated when the outbox sends;
            // a transient lookup failure must not discard a completed catch.
            if (target == null || !ReferenceEquals(target.Sync, this) || !target.IsStillBound() ||
                string.IsNullOrEmpty(craftId) || !target.Save.unlocked_crafts.Contains(craftId) ||
                !target.Save.unlocked_crafts.Contains("t_" + craftId)) return false;
            if (target.Binding.Role == ActorOperationSessionRole.Host) { MarkDirty(); return true; }
            if (!FishingRecipeUnlockMessage.IsValidRequest(target.Binding.LobbyId, target.Binding.HostSteamId,
                    target.Binding.Epoch, target.Binding.LocalActorSteamId, fishId, craftId) ||
                !target.IsStillBound()) return false;
            byte[] payload = null;
            if (FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() &&
                !FishingRecipeUnlockMessage.TryEncode(target.Binding.LobbyId, target.Binding.HostSteamId,
                    target.Binding.Epoch, target.Binding.LocalActorSteamId, fishId, craftId, out payload)) return false;
            if (!target.IsStillBound()) return false;
            if (payload == null && FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() &&
                !FishingRecipeUnlockMessage.TryEncode(target.Binding.LobbyId, target.Binding.HostSteamId,
                    target.Binding.Epoch, target.Binding.LocalActorSteamId, fishId, craftId, out payload)) return false;
            // Only committed native evidence creates a pending entry. The local
            // optimistic list must NEVER acknowledge it: an older host snapshot
            // may replace that list before this intent reaches the host.
            PurgeStaleFishingRecipeTargets();
            for (int i = pendingFishingRecipes.Count - 1; i >= 0; i--)
            {
                var pending = pendingFishingRecipes[i];
                if (pending.CraftId == craftId && ReferenceEquals(pending.Target.Save, target.Save) &&
                    SameSnapshotSession(pending.Target.Binding, target.Binding)) return true;
            }
            if (pendingFishingRecipes.Count >= MaxPendingFishingRecipes)
            {
                WarnSnapshot("Fishing recipe handoff backlog is full; this native unlock was not queued.");
                return false;
            }
            pendingFishingRecipes.Add(new PendingFishingRecipe
            { Target = target, FishId = fishId, CraftId = craftId, Payload = payload });
            // Written when queued, so a member restart before the host snapshot still sends it (decision CE).
            MemberLocalStateGlue.RecordFishOutcome(target.Binding.HostSteamId, fishId, craftId);
            nextFishingRecipePumpAt = 0f;
            return true;
        }

        private void PumpFishingRecipeUnlocks()
        {
            // Host-side reconciliation runs even when no client intent is pending.
            ReconcileKnownFishingRecipes();
            RestoreStoredFishingRecipeUnlocks();
            if (pumpingFishingRecipes || pendingFishingRecipes.Count == 0) return;
            // Schema refusal preserves current completed catches, but it does
            // not make a retired session/save/actor target current again. Purge
            // only passively-proven obsolete entries before the schema gate so
            // a full stale backlog cannot block a later valid native catch.
            PurgeStaleFishingRecipeTargets();
            if (pendingFishingRecipes.Count == 0 || !FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
            float now = Time.realtimeSinceStartup;
            if (now < nextFishingRecipePumpAt) return;
            nextFishingRecipePumpAt = now + FishingRecipeRetrySeconds;
            pumpingFishingRecipes = true;
            try
            {
                // Transport callbacks can enqueue another catch or confirm an
                // entry; never enumerate a mutable outbox across that boundary.
                foreach (var pending in pendingFishingRecipes.ToArray())
                {
                    if (!pendingFishingRecipes.Contains(pending)) continue;
                    bool stillBound = pending.Target.IsStillBound();
                    if (!stillBound) { pendingFishingRecipes.Remove(pending); continue; }
                    if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
                    if (now < pending.NextAttempt) continue;
                    pending.NextAttempt = now + FishingRecipeRetrySeconds;
                    bool current = pending.Target.IsCurrent();
                    if (!current)
                    {
                        // A transient native lookup failure isn't a new save.
                        PurgeStaleFishingRecipeTargets();
                        if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
                        continue;
                    }
                    if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
                    if (pending.Payload == null)
                    {
                        if (!FishingRecipeUnlockMessage.TryEncode(pending.Target.Binding.LobbyId,
                                pending.Target.Binding.HostSteamId, pending.Target.Binding.Epoch,
                                pending.Target.Binding.LocalActorSteamId, pending.FishId, pending.CraftId,
                                out var encoded) || !FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
                        pending.Payload = encoded;
                    }
                    pending.Target.Transport.TrySendFishingRecipeUnlock(pending.Payload, () =>
                        FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() &&
                        pendingFishingRecipes.Contains(pending) && pending.Target.IsStillBound() &&
                        FishingRecipeUnlockMessage.EnsureRecordTypeCoverage());
                    PurgeStaleFishingRecipeTargets();
                    if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
                    // Queue acceptance is not an applied receipt. Keep the exact
                    // intent until a validated host snapshot contains both IDs.
                }
            }
            catch (Exception ex) { WarnSnapshot("Fishing recipe handoff deferred: " + ex.Message); }
            finally { pumpingFishingRecipes = false; }
        }

        private void PurgeStaleFishingRecipeTargets()
        {
            for (int i = pendingFishingRecipes.Count - 1; i >= 0; i--)
                if (!pendingFishingRecipes[i].Target.IsStillBound()) pendingFishingRecipes.RemoveAt(i);
        }

        /// <summary>
        /// Host only. A discovery already in the save proves that its native catch
        /// learned the home and tavern pair, so a pair the canonical list lost is
        /// restored once per save state. Only the two recipe names are written:
        /// no fish, XP, achievement, reward or script runs. A pair in
        /// <c>locked_crafts</c> stays locked.
        /// </summary>
        private void ReconcileKnownFishingRecipes()
        {
            if (!IsHost || !IsOnline || !IsSyncEnabled || !MainGame.game_started) return;
            var save = MainGame.me?.save;
            if (save?.known_fishes == null || save.unlocked_crafts == null || save.locked_crafts == null) return;
            int known = save.known_fishes.Count;
            if (ReferenceEquals(reconciledFishingRecipeSave, save) && reconciledFishingRecipeCount == known) return;
            if (!TryCaptureFishingRecipeTarget(out var target)) return;
            var craftIds = new List<string>();
            foreach (string discovery in target.Save.known_fishes.ToArray())
            {
                if (!FishingRecipeUnlockSync.TryParseDiscovery(discovery, out string fishId) ||
                    !FishingRecipeUnlockSync.IsCatchableFish(fishId) ||
                    !FishingRecipeUnlockSync.TryResolve(fishId, out string craftId) ||
                    !target.IsCurrent()) return;
                if (target.Save.locked_crafts.Contains(craftId) ||
                    target.Save.locked_crafts.Contains("t_" + craftId)) continue;
                if (!craftIds.Contains(craftId)) craftIds.Add(craftId);
            }
            var crafts = target.Save.unlocked_crafts;
            var missing = new List<string>();
            foreach (string craftId in craftIds)
            {
                if (!crafts.Contains(craftId)) missing.Add(craftId);
                if (!crafts.Contains("t_" + craftId)) missing.Add("t_" + craftId);
            }
            if (!target.IsCurrent()) return;
            reconciledFishingRecipeSave = save;
            reconciledFishingRecipeCount = known;
            if (missing.Count == 0) return;
            // Reserve before the first write; no hook or reward runs between the adds.
            int required = crafts.Count + missing.Count;
            if (crafts.Capacity < required) crafts.Capacity = required;
            foreach (string craftId in missing) crafts.Add(craftId);
            MarkDirty();
            ApplyRemote(() =>
            {
                if (!target.IsStillBound()) return;
                RefreshTechDependentState(() => target.IsStillBound());
            });
        }

        // Member only (decision CE). Outcomes that the machine-local store kept for this campaign and host are queued
        // again on the current native target. The pump sends them, and a host snapshot confirms them once. Attempts are
        // throttled and repeat until a bound store and a current target exist.
        private void RestoreStoredFishingRecipeUnlocks()
        {
            if (IsHost || pumpingFishingRecipes || ReferenceEquals(restoredFishingRecipeGeneration, fishingRecipeGeneration)) return;
            float now = Time.realtimeSinceStartup;
            if (now < nextFishingRestoreAt) return;
            nextFishingRestoreAt = now + FishingRecipeRetrySeconds;
            if (!TryCaptureFishingRecipeTarget(out var target)) return;
            List<MemberFishOutcomeEntry> stored;
            if (!MemberLocalStateGlue.TryCopyStoredFish(target.Binding.HostSteamId, out stored)) return;
            restoredFishingRecipeGeneration = fishingRecipeGeneration;
            foreach (MemberFishOutcomeEntry fish in stored)
            {
                if (pendingFishingRecipes.Count >= MaxPendingFishingRecipes) break;
                bool held = false;
                foreach (var pending in pendingFishingRecipes)
                    if (pending.CraftId == fish.CraftId) { held = true; break; }
                if (!held)
                    pendingFishingRecipes.Add(new PendingFishingRecipe
                    { Target = target, FishId = fish.FishId, CraftId = fish.CraftId });
            }
            nextFishingRecipePumpAt = 0f;
        }

        private void ConfirmFishingRecipeUnlocks(ActorOperationSessionBinding binding, GameSave save,
            TechSnapshot snapshot)
        {
            if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() || pendingFishingRecipes.Count == 0) return;
            var crafts = snapshot.CopyStrings(TechSnapshotCodec.UnlockedCrafts);
            for (int i = pendingFishingRecipes.Count - 1; i >= 0; i--)
            {
                var pending = pendingFishingRecipes[i];
                bool stillBound = ReferenceEquals(pending.Target.Save, save) && pending.Target.IsStillBound();
                if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
                if (stillBound &&
                    SameSnapshotSession(binding, pending.Target.Binding) &&
                    crafts.Contains(pending.CraftId) && crafts.Contains("t_" + pending.CraftId))
                {
                    pendingFishingRecipes.RemoveAt(i);
                    MemberLocalStateGlue.ForgetFishOutcome(pending.CraftId);
                }
            }
        }

        private void ReceiveFishingRecipeUnlock(CSteamID sender, byte[] payload)
        {
            if (receivingFishingRecipe || !IsHost || !FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() ||
                !FishingRecipeUnlockMessage.TryDecode(payload, out var message)) return;
            receivingFishingRecipe = true;
            try
            {
                if (!TryCaptureFishingRecipeTarget(out var target) ||
                    !FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() ||
                    target.Binding.Role != ActorOperationSessionRole.Host ||
                    message.LobbyId != target.Binding.LobbyId || message.HostSteamId != target.Binding.HostSteamId ||
                    message.Epoch != target.Binding.Epoch || message.ActorSteamId != sender.m_SteamID ||
                    !IsExpectedRemotePeer(sender) || !IsSnapshotLobbyMember(sender) ||
                    SteamLobbyManager.Instance?.IsPeerCompatibilityValidated(sender) != true ||
                    !target.IsCurrent()) return;
                if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
                // A client-observed unlock, not server-verified fishing success.
                // Accept only an actual catchable fish and its exact native recipe
                // derivation; a payload cannot name an arbitrary blueprint pair.
                bool catchable = false;
                foreach (var fish in GameBalance.me.fishes_data)
                    if (fish != null && !string.IsNullOrEmpty(fish.item_id) &&
                        ItemDefinition.StaticGetNameWithoutQualitySuffix(fish.item_id) == message.FishId)
                    { catchable = true; break; }
                bool resolved = FishingRecipeUnlockSync.TryResolve(message.FishId, out var craftId);
                if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() || !catchable || !resolved ||
                    craftId != message.CraftId || !target.IsCurrent() ||
                    !IsExpectedRemotePeer(sender) || !IsSnapshotLobbyMember(sender) ||
                    SteamLobbyManager.Instance?.HasCachedPeerCompatibility(sender.m_SteamID) != true ||
                    !target.IsStillBound()) return;
                if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
                var crafts = target.Save.unlocked_crafts;
                string tavernCraft = "t_" + craftId;
                bool addCraft = !crafts.Contains(craftId), addTavern = !crafts.Contains(tavernCraft);
                // Reserve before either write. No scripts, hooks, drops, reward
                // replay or UI callbacks occur between the membership writes.
                int required = crafts.Count + (addCraft ? 1 : 0) + (addTavern ? 1 : 0);
                if (crafts.Capacity < required) crafts.Capacity = required;
                if (addCraft) crafts.Add(craftId);
                if (addTavern) crafts.Add(tavernCraft);
                if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
                // Duplicate retries still request a fresh canonical confirmation.
                MarkDirty();
                if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
                if (addCraft || addTavern)
                    ApplyRemote(() =>
                    {
                        if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() || !target.IsStillBound() ||
                            !FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;
                        RefreshTechDependentState(() => FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() &&
                            target.IsStillBound() && FishingRecipeUnlockMessage.EnsureRecordTypeCoverage());
                    });
            }
            catch (Exception ex) { WarnSnapshot("Rejected fishing recipe handoff: " + ex.Message); }
            finally { receivingFishingRecipe = false; }
        }
    }
}
