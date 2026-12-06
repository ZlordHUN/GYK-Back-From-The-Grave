using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class QuestSideEffectSync
    {
        private const float PersonalRewardSourceConverted = 1f;
        private const float PersonalRewardSourceLegacyAmbiguous = 2f;
        private const float PersonalRewardSourceSanitized = 3f;
        private static readonly HashSet<string> AppliedThisSession = new HashSet<string>();

        public static void ResetSession()
        {
            AppliedThisSession.Clear();
            ObserverReplayMarks.ClearForSession();
            nextStoryItemReconcileAt = 0f;
            nextStoryTokenWorldCleanupAt = 0f;
            storyTokenWorldCursors.Clear();
            storyTokenDropCursors.Clear();
            ResetStoryItemRecordSession();
            ResetTypedCampaignCache();
            StoryGrantLedger.ResetSession();
        }

        /// <summary>
        /// Reconcile durable observer effects for quests that are already complete.
        /// This covers late join, profile restore, and saves made before a personal
        /// reward receipt existed.
        /// </summary>
        public static void ReconcileSucceededQuestEffects()
        {
            QuestSystem quests = MainGame.me?.save?.quests;
            if (quests == null)
                return;

            string[] questIds =
                StoryCatalogRuntime.GetQuestIdsWithObserverSuccessEffects();
            // One session check for the whole reconcile pass. A grant it refuses
            // is not receipted, so the next reconcile at a session enable delivers it.
            Func<bool> sessionCurrent = CaptureCurrentSessionCheck();
            for (int i = 0; i < questIds.Length; i++)
            {
                if (quests.IsQuestSucced(questIds[i]))
                {
                    bool hasPersonalRewardSource =
                        StoryCatalogRuntime.GetPersonalRewardSource(
                            questIds[i]) != null;
                    ApplySucceededQuestParameterRepair(questIds[i]);
                    // A starter source always allocates in full. In a typed campaign
                    // so does every other quest grant: only the receipt proves a
                    // delivery there, never the copies the character already holds.
                    ApplySucceededQuestPersonalItemGrants(
                        questIds[i],
                        hasPersonalRewardSource || IsTypedCampaignGame(),
                        sessionCurrent);
                    ReconcilePersonalRewardSourceContainer(questIds[i]);
                    ApplySucceededQuestGlobalScripts(questIds[i]);
                }
            }

            // The campaign ledger delivers what its events still owe this character.
            StoryGrantLedger.DeliverDue();
        }

        public static void ReconcileCurrentQuestEffects()
        {
            QuestSystem quests = MainGame.me?.save?.quests;
            if (quests == null)
                return;

            string[] questIds =
                StoryCatalogRuntime.GetQuestIdsWithObserverStartEffects();
            for (int i = 0; i < questIds.Length; i++)
            {
                if (quests.IsQuestCurrent(questIds[i]))
                    ApplyObserverStartEffects(questIds[i]);
            }
        }

        public static void ReconcileSucceededQuestParameters()
        {
            ReconcileSucceededQuestEffects();
        }

        public static void ApplySucceededQuestParameterRepair(string questId)
        {
            ApplyDurableEffects(
                StoryCatalogRuntime.GetObserverSuccessEffects(questId),
                $"succeeded quest '{questId}'");
        }

        public static void OnLocalQuestStarted(string questId)
        {
            ApplyObserverStartEffects(questId);
        }

        public static void OnRemoteQuestStarted(string questId)
        {
            ApplyObserverStartEffects(questId);
        }

        private static void ApplyObserverStartEffects(string questId)
        {
            QuestSystem quests = MainGame.me?.save?.quests;
            if (quests == null || !quests.IsQuestCurrent(questId) ||
                quests.IsQuestSucced(questId) || quests.IsQuestFaild(questId))
            {
                return;
            }

            ApplyDurableEffects(
                StoryCatalogRuntime.GetObserverStartEffects(questId),
                $"active quest '{questId}'");
        }

        private static bool SetPlayerParam(
            WorldGameObject player,
            string paramName,
            float value,
            string ownership)
        {
            if (player?.data == null || string.IsNullOrEmpty(paramName))
                return false;

            string canonical =
                StateOwnershipPolicy.CanonicalizePlayerGameResParameterKey(paramName);
            StateOwnershipKind kind =
                StateOwnershipPolicy.ClassifyPlayerGameResParameter(canonical).Ownership;
            // Shared campaign values are written only by the host (or offline play).
            // A client receives them from the host's campaign checkpoint, which
            // PlayerParitySync.MergeCampaignParams applies, and from live sync.
            bool campaign = ownership == "shared_campaign" &&
                kind == StateOwnershipKind.Campaign &&
                IsCampaignStateWriteAuthority() &&
                StateOwnershipPolicy.IsValidPlayerGameResCampaignValue(canonical, value);
            bool localConfiguration = ownership == "local_configuration" &&
                kind == StateOwnershipKind.LocalConfiguration &&
                canonical == "do_not_show_wgo_qualities" && (value == 0f || value == 1f);
            bool session = ownership == "session_runtime" &&
                kind == StateOwnershipKind.SessionRuntime &&
                (canonical == "lock_tp" || canonical == "lock_tp_param") &&
                (value == 0f || value == 1f) &&
                !CutsceneSyncPatches.HasLocalObservedControlLease;
            if (!campaign && !localConfiguration && !session)
            {
                return false;
            }

            float current = player.data.GetParam(canonical, 0f);
            if (Mathf.Abs(current - value) < 0.0001f)
            {
                return false;
            }

            player.data.SetParam(canonical, value);
            if (localConfiguration)
                LocalConfigurationGameResStore.CaptureMutation(
                    player.data.GetParams(), canonical);
            if (string.Equals(
                    paramName,
                    "do_not_show_wgo_qualities",
                    StringComparison.Ordinal))
            {
                MainGame.me?.player_component?.CheckShowWGOQuality();
            }
            return true;
        }

        internal static void ApplyTaskMilestoneDurableEffects(
            StoryCatalogTaskMilestone milestone)
        {
            if (milestone == null)
                return;

            ApplyDurableEffects(
                milestone.playerParamRepairs,
                milestone.playerParamMinimums,
                milestone.taskStateMinimums,
                milestone.unlockedTechs,
                milestone.unlockedPhrases,
                milestone.blacklistedPhrases,
                milestone.unlockedCrafts,
                milestone.completedOneTimeCrafts,
                $"task milestone '{milestone.milestoneId}'");
        }

        private static bool TryResolveLocalCampaignProjection(
            out WorldGameObject player)
        {
            player = null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online != null && online.IsOnlineCoopEnabled)
            {
                return SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle _, out player,
                    out CharacterHandleFailure _);
            }
            player = MainGame.me?.player;
            return player?.data != null;
        }

        /// <summary>
        /// Captures the session this grant pass belongs to and returns a predicate
        /// that stays true only while that same session binding is current. Offline
        /// play has no co-op session, so its predicate holds only while the game and
        /// save objects stay the same. Null when an online session is not yet bound:
        /// the callers then refuse, and the story reconcile applies the grant later.
        /// </summary>
        internal static Func<bool> CaptureCurrentSessionCheck()
        {
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            if (coop == null || !coop.IsOnlineCoopEnabled)
            {
                MainGame game = MainGame.me;
                GameSave save = game?.save;
                if (save == null)
                    return null;
                return () =>
                {
                    try
                    {
                        OnlineCoopManager current = OnlineCoopManager.Instance;
                        return (current == null || !current.IsOnlineCoopEnabled) &&
                            ReferenceEquals(MainGame.me, game) &&
                            ReferenceEquals(MainGame.me?.save, save);
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                };
            }

            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            if (transport == null ||
                !transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding captured) ||
                captured == null)
            {
                return null;
            }
            return () =>
            {
                try
                {
                    return transport.TryGetStateReceiverSession(
                            out ActorOperationSessionBinding current) &&
                        ReferenceEquals(current, captured);
                }
                catch (Exception)
                {
                    return false;
                }
            };
        }

        /// <summary>
        /// True when this client may write shared campaign state: offline play, or
        /// the online host. A non-host client receives campaign values from the host's
        /// checkpoint and sync instead of writing them itself.
        /// </summary>
        internal static bool IsCampaignStateWriteAuthority()
        {
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            return coop == null || !coop.IsOnlineCoopEnabled || coop.IsHost;
        }

        /// <summary>
        /// True only for an online host. Used by the host-only starter-chest writers,
        /// which never run offline (their caller requires an online host).
        /// </summary>
        private static bool IsOnlineHostAuthority()
        {
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            return coop != null && coop.IsOnlineCoopEnabled && coop.IsHost;
        }

        private static Item ResolveLocalPlayerData()
        {
            return TryResolveLocalCampaignProjection(out WorldGameObject player)
                ? player.data : null;
        }

        // A positive answer is a property of how this game was opened, so it is kept
        // for the exact game, save and save slot objects it was read for.
        private static readonly TypedCampaignAnswer typedCampaignAnswer = new TypedCampaignAnswer();

        private static void ResetTypedCampaignCache() => typedCampaignAnswer.Reset();

        /// <summary>
        /// True when the running game was opened from a typed campaign checkpoint
        /// save: its save slot carries a checkpoint materialization receipt, the
        /// same evidence <see cref="StoryGrantLedger"/> binds its campaign store
        /// from. There only a character's own receipt proves that a catalogued
        /// personal grant was delivered. Copies of the item it holds are never
        /// evidence, so the reconcile passes give the full count (see
        /// <see cref="PersonalGrantAllocationRule"/>). A legacy save or a game with
        /// no slot answers false and keeps the catch-up amount.
        /// <para>
        /// The host reads its stored discovery receipt. A member's received slot
        /// is not in that table, so its positive answer comes from the current
        /// authenticated receiver owner and exact native slot. The member query is
        /// uncached, which makes slot replacement and reconnects take effect at
        /// once. Host discovery answers remain cached for the exact game, save and
        /// slot; a failed read answers false and is not kept.
        /// </para>
        /// </summary>
        internal static bool IsTypedCampaignGame()
        {
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            SaveSlotData slot = game?.save_slot;
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            if (coop != null && coop.IsOnlineCoopEnabled && !coop.IsHost)
                return SaveTransferManager.IsCurrentReceivedTypedCampaignSlot(
                    game, save, slot);
            return typedCampaignAnswer.Evaluate(game, save, slot, () =>
            {
                bool found = CheckpointNativeMaterializationPatches.TryGetDiscoveredReceipt(slot,
                    PlatformSpecific.GetSaveFolder(),
                    out CheckpointNativeMaterializationReadReceipt receipt);
                return TypedCampaignAnswer.IsTypedSlot(found, receipt?.Record);
            });
        }

        private static void ApplyDurableEffects(
            StoryCatalogObserverSuccess effects,
            string source)
        {
            if (effects == null)
                return;

            ApplyDurableEffects(
                effects.playerParamRepairs,
                effects.playerParamMinimums,
                effects.taskStateMinimums,
                effects.unlockedTechs,
                effects.unlockedPhrases,
                effects.blacklistedPhrases,
                effects.unlockedCrafts,
                effects.completedOneTimeCrafts,
                source);
        }

        private static void ApplyDurableEffects(
            StoryCatalogPlayerParamRepair[] repairs,
            StoryCatalogPlayerParamRepair[] minimums,
            StoryCatalogTaskStateRepair[] taskMinimums,
            string[] unlockedTechs,
            string[] unlockedPhrases,
            string[] blacklistedPhrases,
            string[] unlockedCrafts,
            string[] completedOneTimeCrafts,
            string source)
        {
            TryResolveLocalCampaignProjection(out WorldGameObject player);
            GameSave save = MainGame.me?.save;
            if (player?.data == null || save == null)
                return;

            int changedParams = 0;
            repairs = repairs ?? new StoryCatalogPlayerParamRepair[0];
            for (int i = 0; i < repairs.Length; i++)
            {
                StoryCatalogPlayerParamRepair repair = repairs[i];
                if (ShouldSkipRepair(repair))
                    continue;
                if (SetPlayerParam(player, repair.key, repair.value, repair.ownership))
                    changedParams++;
            }

            minimums = minimums ?? new StoryCatalogPlayerParamRepair[0];
            Func<bool> campaignCurrent = CaptureCurrentSessionCheck();
            for (int i = 0; i < minimums.Length; i++)
            {
                StoryCatalogPlayerParamRepair minimum = minimums[i];
                if (ShouldSkipRepair(minimum))
                {
                    continue;
                }
                if (minimum.ownership == "contextual_split" &&
                    minimum.key == "body_max")
                {
                    if (PersonalBuffState.TryEnsureCampaignBodyCapacityMinimum(
                            player.data.GetParams(), save.buffs,
                            minimum.value, source, campaignCurrent,
                            out bool capacityChanged, out string error))
                    {
                        if (capacityChanged)
                            changedParams++;
                    }
                    else
                    {
                        CoopMod.Logger.LogWarning(
                            "[QuestSideEffectSync] Deferred body capacity repair: " + error);
                    }
                    continue;
                }
                if (player.data.GetParam(minimum.key, 0f) >= minimum.value)
                    continue;
                if (SetPlayerParam(player, minimum.key, minimum.value, minimum.ownership))
                    changedParams++;
            }

            int changedTasks = ApplyTaskStateMinimums(save, taskMinimums);
            int changedUnlocks = ApplyUnlocks(
                save,
                unlockedTechs,
                unlockedPhrases,
                blacklistedPhrases,
                unlockedCrafts,
                completedOneTimeCrafts);

            if (changedParams > 0)
            {
                PlayerParitySync.Instance?.NotifyLocalCampaignMutation();
                PlayerParitySync.Instance?.SendLocalSnapshot(force: false);
            }
            if (changedTasks > 0)
                QuestSync.Instance?.MarkDirty();
            if (changedUnlocks > 0)
                TechSync.Instance?.MarkDirty();
            if (changedParams + changedTasks + changedUnlocks == 0)
                return;

            CoopMod.Logger.LogInfo(
                $"[QuestSideEffectSync] Reconciled {source}: " +
                $"params={changedParams}, tasks={changedTasks}, " +
                $"unlocks={changedUnlocks}");
        }

        private static bool ShouldSkipRepair(StoryCatalogPlayerParamRepair repair)
        {
            if (repair == null)
                return true;

            QuestSystem quests = MainGame.me?.save?.quests;
            string[] blockers = repair.unlessQuestSucceeded ?? new string[0];
            for (int i = 0; i < blockers.Length; i++)
            {
                if (!StoryCatalogRuntime.IsKnownQuestId(blockers[i]))
                    return true;
                if (quests?.IsQuestSucced(blockers[i]) == true)
                    return true;
            }

            string[] reachedBlockers = repair.unlessQuestReached ??
                new string[0];
            for (int i = 0; i < reachedBlockers.Length; i++)
            {
                string blocker = reachedBlockers[i];
                if (!StoryCatalogRuntime.IsKnownQuestId(blocker))
                    return true;
                if (quests != null &&
                    (quests.IsQuestCurrent(blocker) ||
                     quests.IsQuestSucced(blocker) ||
                     quests.IsQuestFaild(blocker)))
                {
                    return true;
                }
            }
            return false;
        }

        private static int ApplyTaskStateMinimums(
            GameSave save,
            StoryCatalogTaskStateRepair[] repairs)
        {
            // Shared NPC task state is written only by the host, or offline. A member in an online session
            // never writes a minimum here (decision 117, O12 b). The host applies the same minimum when it applies
            // the transition, and its quest snapshot carries the result to members.
            if (!IsCampaignStateWriteAuthority())
                return 0;
            if (save?.known_npcs == null || repairs == null)
                return 0;

            int changed = 0;
            for (int i = 0; i < repairs.Length; i++)
            {
                StoryCatalogTaskStateRepair repair = repairs[i];
                string npcId = StoryCatalogRuntime.ResolveKnownNpcId(repair.npcId);
                // A repair never recreates an NPC a story script removed from the journal (decision C13): such a
                // record is only looked up, and a missing one stays missing until the story touches it again.
                KnownNPC npc = StoryRemovalGuard.IsGuardedNpc(npcId)
                    ? save.known_npcs.GetNPC(npcId)
                    : save.known_npcs.GetOrCreateNPC(npcId);
                if (npc == null)
                    continue;
                KnownNPC.TaskState.State target =
                    string.Equals(repair.state, "Complete", StringComparison.Ordinal)
                        ? KnownNPC.TaskState.State.Complete
                        : KnownNPC.TaskState.State.Visible;
                KnownNPC.TaskState.State current = npc.GetQuestState(repair.taskId);
                if (current == KnownNPC.TaskState.State.Complete || current == target)
                    continue;

                npc.SetQuestState(repair.taskId, target);
                changed++;
            }

            if (changed > 0)
            {
                GUIElements.me?.relation?.npc_tasks?.Redraw();
            }
            return changed;
        }

        private static int ApplyUnlocks(
            GameSave save,
            string[] unlockedTechs,
            string[] unlockedPhrases,
            string[] blacklistedPhrases,
            string[] unlockedCrafts,
            string[] completedOneTimeCrafts)
        {
            int changed = 0;
            unlockedTechs = unlockedTechs ?? new string[0];
            for (int i = 0; i < unlockedTechs.Length; i++)
            {
                if (save.unlocked_techs.Contains(unlockedTechs[i]))
                    continue;
                // Native UnlockTech copies the technology's own recipes past UnlockCraft. A technology that
                // carries a retired recipe is restored on the host or offline, and only the retired recipe the
                // call added is locked again (decision C13); the player has paid for the technology. A member
                // leaves it to the host's snapshot, so a repair never relays that unlock to the host.
                GameBalance balance = GameBalance.me;
                TechDefinition tech = balance?.GetDataOrNull<TechDefinition>(unlockedTechs[i]);
                List<string> techCrafts = tech?.crafts;
                if (StoryRemovalGuard.GrantsGuardedCraft(techCrafts) && !IsCampaignStateWriteAuthority())
                    continue;

                StoryTechnologyRepairFlow.Scope repairFlowScope = null;
                if (StoryTechnologyRepairFlow.IsCatalogRepairTechnology(unlockedTechs[i]))
                {
                    if (!StoryTechnologyRepairFlow.TryGetAffectedNpc(
                            unlockedTechs[i], tech?.flowscript, out string affectedNpcId))
                    {
                        CoopMod.Logger.LogWarning(
                            "[QuestSideEffectSync] Deferred technology repair with an unexpected NPC-creating flow: " +
                            unlockedTechs[i]);
                        continue;
                    }

                    bool affectedNpcMissing = save.known_npcs == null ||
                        save.known_npcs.GetNPC(affectedNpcId) == null;
                    if (affectedNpcMissing)
                    {
                        if (!StoryTechnologyRepairFlow.IsApplyTechFlowSuppressionReady)
                        {
                            if (StoryTechnologyRepairFlow.TryMarkUnavailableRepairWarning())
                                CoopMod.Logger.LogWarning(
                                    "[QuestSideEffectSync] Deferred missing-NPC technology repair because the " +
                                    "native ApplyTech flow call was not validated by Harmony.");
                            continue;
                        }

                        OnlineCoopManager coop = OnlineCoopManager.Instance;
                        bool onlineAtCapture = coop != null && coop.IsOnlineCoopEnabled;
                        if (!StoryTechnologyRepairFlow.CanRepairMissingNpcTechnology(
                                onlineAtCapture, coop?.IsHost == true))
                            continue;

                        MainGame game = MainGame.me;
                        GameSave targetSave = save;
                        Func<bool> sessionCurrent = CaptureCurrentSessionCheck();
                        Func<bool> repairCurrent = () => sessionCurrent != null &&
                            ReferenceEquals(MainGame.me, game) &&
                            ReferenceEquals(game?.save, targetSave) &&
                            ReferenceEquals(GameBalance.me, balance) &&
                            ReferenceEquals(balance?.GetDataOrNull<TechDefinition>(unlockedTechs[i]), tech) &&
                            ReferenceEquals(OnlineCoopManager.Instance, coop) &&
                            (onlineAtCapture
                                ? coop.IsOnlineCoopEnabled && coop.IsHost && sessionCurrent()
                                : (coop == null || !coop.IsOnlineCoopEnabled) && sessionCurrent()) &&
                            IsCampaignStateWriteAuthority() &&
                            (targetSave.known_npcs == null ||
                                targetSave.known_npcs.GetNPC(affectedNpcId) == null);

                        if (!StoryTechnologyRepairFlow.TryBeginCatalogRepair(
                                game, targetSave, balance, tech, unlockedTechs[i], tech.flowscript,
                                affectedNpcMissing, repairCurrent, out repairFlowScope) ||
                            !repairFlowScope.IsStillCurrent)
                        {
                            repairFlowScope?.Dispose();
                            continue;
                        }
                    }
                }

                string[] withheld = StoryRemovalGuard.GuardedCraftsAbsentFrom(techCrafts, save.unlocked_crafts);
                using (repairFlowScope)
                    save.UnlockTech(unlockedTechs[i]);
                StoryRemovalGuard.LockWithheldCrafts(withheld, save.unlocked_crafts, save.LockCraft);
                changed++;
            }

            unlockedPhrases = unlockedPhrases ?? new string[0];
            for (int i = 0; i < unlockedPhrases.Length; i++)
            {
                if (save.unlocked_phrases.Contains(unlockedPhrases[i]))
                    continue;
                save.UnlockPhrase(unlockedPhrases[i]);
                changed++;
            }

            // A phrase a native script took off the blacklist stays off (decision C13).
            blacklistedPhrases = StoryRemovalGuard.FilterBlacklistedPhrases(blacklistedPhrases) ?? new string[0];
            for (int i = 0; i < blacklistedPhrases.Length; i++)
            {
                if (save.black_list_of_phrases.Contains(blacklistedPhrases[i]))
                    continue;
                save.AddPhraseToBlackList(blacklistedPhrases[i]);
                changed++;
            }

            changed += ApplyStoryCrafts(save, unlockedCrafts, completedOneTimeCrafts);
            return changed;
        }

        public static void ApplyNewSucceededQuests(HashSet<string> previousSucceeded, List<string> currentSucceeded)
        {
            if (currentSucceeded == null)
                return;

            for (int i = 0; i < currentSucceeded.Count; i++)
            {
                string questId = currentSucceeded[i];
                if (previousSucceeded != null && previousSucceeded.Contains(questId))
                    continue;

                OnRemoteQuestSucceeded(questId);
            }
        }

        public static void OnLocalQuestSucceeded(string questId)
        {
            ApplySucceededQuestParameterRepair(questId);
            Func<bool> sessionCurrent = CaptureCurrentSessionCheck();
            // A quest this game ends while it watches another player's live story scene was ended by that
            // player's progress (a host ends it from the member's merged state). The scene's reward then runs
            // in the other player's game, not here, so this character gets its quest items like any watcher.
            // Writing only the receipt here would lose them. The grant is receipt-guarded, so a reward this
            // game also delivers later cannot add a second copy.
            bool watchingRemoteScene = Patches.CutsceneSyncPatches.HasAnyLiveRemoteCutsceneSession();
            if (StoryCatalogRuntime.GetPersonalRewardSource(questId) != null || watchingRemoteScene)
            {
                if (watchingRemoteScene && StoryCatalogRuntime.GetObserverSuccessPersonalItemGrants(questId)?.Length > 0)
                    CoopMod.Logger.LogInfo($"[QuestSideEffectSync] Quest '{questId}' ended here during another " +
                        "player's live story scene; this character gets its quest items as a watcher");
                ApplySucceededQuestPersonalItemGrants(questId, true, sessionCurrent);
            }
            else
                RecordSucceededQuestPersonalItemGrantReceipts(questId, sessionCurrent);
            ReconcilePersonalRewardSourceContainer(questId);
            StoryGrantLedger.OnQuestSucceeded(questId);
        }

        public static void OnRemoteQuestSucceeded(string questId)
        {
            ApplySucceededQuestParameterRepair(questId);
            ApplySucceededQuestPersonalItemGrants(questId, true,
                CaptureCurrentSessionCheck());
            ReconcilePersonalRewardSourceContainer(questId);

            ApplySucceededQuestGlobalScripts(questId);
            StoryGrantLedger.OnQuestSucceeded(questId);
        }

        private static void ApplySucceededQuestGlobalScripts(string questId)
        {

            if (string.IsNullOrEmpty(questId))
                return;

            string[] scripts =
                StoryCatalogRuntime.GetObserverSuccessScripts(questId);
            // Reconciliation can arrive during a remote dialogue/cutscene.
            // Its global unlock tail must not bypass the acquisition lease.
            if (scripts.Length == 0 || CutsceneSyncPatches.HasLocalObservedControlLease ||
                !AppliedThisSession.Add(questId))
                return;

            for (int i = 0; i < scripts.Length; i++)
            {
                try
                {
                    RunGlobalFlowScript(scripts[i]);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning($"[QuestSideEffectSync] Failed to run '{scripts[i]}' for quest '{questId}': {ex.Message}");
                }
            }
        }

        public static bool IsPersonalGrantReceipt(string paramName)
        {
            return StoryCatalogRuntime.IsPersonalGrantReceiptId(paramName);
        }

        public static List<string> CapturePersonalGrantReceipts()
        {
            return CapturePersonalGrantReceipts(ResolveLocalPlayerData());
        }

        public static List<string> CapturePersonalGrantReceipts(Item data)
        {
            var receipts = new List<string>();
            if (data == null)
                return receipts;

            string[] receiptIds =
                StoryCatalogRuntime.GetPersonalGrantReceiptIds();
            for (int i = 0; i < receiptIds.Length; i++)
            {
                if (data.GetParam(receiptIds[i], 0f) >= 0.5f)
                    receipts.Add(receiptIds[i]);
            }
            return receipts;
        }

        // The two receipt writers below take a fence and refuse without one: the
        // unfenced public overloads had no callers and are gone. A false result
        // means the receipts may be partly written, and nothing after the refused
        // write is written. A receipt left unwritten leaves its grant owed to a
        // later reconcile. In a game opened from a typed campaign checkpoint that
        // reconcile gives the full count, because only a receipt proves delivery
        // there; in any other game it tops the item up only to its catch-up amount.
        internal static bool ClearPersonalGrantReceipts(Item data, Func<bool> canMutate)
        {
            if (data == null || canMutate == null)
                return false;

            string[] receiptIds =
                StoryCatalogRuntime.GetPersonalGrantReceiptIds();
            for (int i = 0; i < receiptIds.Length; i++)
            {
                if (!canMutate()) return false;
                data.SetParam(receiptIds[i], 0f);
            }
            return canMutate();
        }

        internal static bool ApplyPersonalGrantReceipts(
            Item data, IEnumerable<string> receiptIds, Func<bool> canMutate)
        {
            if (data == null || receiptIds == null || canMutate == null)
                return false;

            foreach (string receiptId in receiptIds)
            {
                if (IsPersonalGrantReceipt(receiptId))
                {
                    if (!canMutate()) return false;
                    data.SetParam(receiptId, 1f);
                }
            }
            return canMutate();
        }

        /// <summary>
        /// Older profiles contain authoritative personal inventory but either no
        /// story-grant receipts or no receipts for task-based grants. Treat
        /// rewards from completed story state as received so consumed or sold
        /// items are not recreated during reconciliation.
        /// </summary>
        public static int AdoptLegacyStoryGrantReceipts()
        {
            // The host's own session-enable call: capture the game, its save and
            // the resolved local character with that character's data, and let
            // every receipt write confirm the same four are still current.
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            WorldGameObject player = null;
            Item data = null;
            if (save != null && TryResolveLocalCampaignProjection(out player))
                data = player?.data;
            if (game == null || save == null || player == null || data == null)
                return 0;

            Func<bool> targetCurrent = () =>
            {
                try
                {
                    return ReferenceEquals(MainGame.me, game) &&
                        ReferenceEquals(MainGame.me?.save, save) &&
                        TryResolveLocalCampaignProjection(out WorldGameObject current) &&
                        ReferenceEquals(current, player) &&
                        ReferenceEquals(current?.data, data);
                }
                catch (Exception)
                {
                    return false;
                }
            };

            int adopted = AdoptLegacyStoryGrantReceipts(save, data, targetCurrent);
            if (targetCurrent())
            {
                PlayerParamSync.Instance?.MarkDirty();
                return adopted;
            }

            // The adoption marker is only written by a run that stayed current, so
            // a stopped run is simply repeated at the next session enable.
            CoopMod.Logger.LogWarning(
                "[QuestSideEffectSync] Legacy receipt adoption stopped: the " +
                "game, save or local character changed during the pass");
            return adopted;
        }

        public static int AdoptLegacyStoryGrantReceipts(GameSave save, Item data, Func<bool> canMutate)
        {
            QuestSystem quests = save?.quests;
            if (quests == null || data == null || canMutate == null || !canMutate())
                return 0;
            if (data.GetParam(
                    StoryCatalogRuntime.LegacyReceiptAdoptionId,
                    0f) >= 0.5f)
            {
                return 0;
            }

            int adopted = 0;
            string[] questIds =
                StoryCatalogRuntime.GetQuestIdsWithObserverSuccessEffects();
            for (int i = 0; i < questIds.Length; i++)
            {
                if (!quests.IsQuestSucced(questIds[i]))
                    continue;

                var starterSource = StoryCatalogRuntime.GetPersonalRewardSource(questIds[i]);
                if (starterSource != null && !IsLegacyStarterSource(FindPersonalRewardSourceContainer(starterSource), starterSource))
                    continue;
                if (!CanDeliverPersonalRewardSource(questIds[i]))
                    continue;

                StoryCatalogPersonalItemGrant[] grants =
                    StoryCatalogRuntime.GetObserverSuccessPersonalItemGrants(
                        questIds[i]);
                for (int j = 0; j < grants.Length; j++)
                {
                    StoryCatalogPersonalItemGrant grant = grants[j];
                    if (grant == null ||
                        data.GetParam(grant.receiptId, 0f) >= 0.5f)
                    {
                        continue;
                    }

                    if (!canMutate()) return adopted;
                    data.SetParam(grant.receiptId, 1f);
                    adopted++;
                }
            }

            KnownNPCList knownNpcs = save?.known_npcs;
            StoryCatalogTaskMilestone[] milestones =
                StoryCatalogRuntime.GetTaskMilestones();
            for (int i = 0; i < milestones.Length; i++)
            {
                StoryCatalogTaskMilestone milestone = milestones[i];
                string knownNpcId =
                    StoryCatalogRuntime.ResolveKnownNpcId(milestone.npcId);
                KnownNPC npc = knownNpcs?.GetNPC(knownNpcId);
                if (npc == null || !StoryCatalogRuntime.IsTaskMilestoneActive(
                        milestone,
                        npc.GetQuestState(milestone.taskId)))
                {
                    continue;
                }

                StoryCatalogPersonalItemGrant[] grants =
                    milestone.personalItemGrants ??
                    new StoryCatalogPersonalItemGrant[0];
                for (int j = 0; j < grants.Length; j++)
                {
                    StoryCatalogPersonalItemGrant grant = grants[j];
                    if (grant == null ||
                        data.GetParam(grant.receiptId, 0f) >= 0.5f)
                    {
                        continue;
                    }

                    if (!canMutate()) return adopted;
                    data.SetParam(grant.receiptId, 1f);
                    adopted++;
                }
            }

            if (!canMutate()) return adopted;
            data.SetParam(StoryCatalogRuntime.LegacyReceiptAdoptionId, 1f);
            if (adopted > 0)
            {
                CoopMod.Logger.LogInfo(
                    $"[QuestSideEffectSync] Adopted {adopted} completed-story " +
                    "grant receipt(s) for a legacy personal profile without " +
                    "recreating consumed items");
            }
            return adopted;
        }

        public static void EnsureLocalCutscenePersonalItemGrantAllocation(
            string scriptName)
        {
            if (string.IsNullOrEmpty(scriptName))
                return;

            CutscenePersonalGrantMutationFence mutationFence = CaptureCutsceneMutationFence();
            StoryGrantCutsceneFence capture =
                StoryGrantLedger.CaptureCutsceneCompletion(scriptName);

            bool allocated = CutscenePersonalGrantMutationFence.RunIfCurrent(
                mutationFence, CaptureCutsceneMutationFence(), () =>
                    ApplyPersonalItemGrants(
                        StoryCatalogRuntime.GetCutscenePersonalItemGrants(scriptName),
                        $"authoritative cutscene '{scriptName}'",
                        grantFullObserverAllocation: false,
                        isCurrent: () => mutationFence.Matches(
                            CaptureCutsceneMutationFence())));
            if (!allocated || !mutationFence.Matches(CaptureCutsceneMutationFence()))
                return;

            // The host records the cutscene's catalogued personal grants as campaign
            // events, so they are durable beyond this character's own legacy receipt.
            if (StoryCatalogRuntime.TryGetCutsceneForScript(scriptName,
                    out StoryCatalogCutscene cutscene))
                StoryGrantLedger.OnCutsceneCompleted(cutscene.cutsceneId, capture);
        }

        public static void ApplyRemoteCutscenePersonalItemGrants(
            string scriptName)
        {
            if (string.IsNullOrEmpty(scriptName))
                return;

            CutscenePersonalGrantMutationFence mutationFence = CaptureCutsceneMutationFence();
            ApplyRemoteCutscenePersonalItemGrants(scriptName,
                StoryGrantLedger.CaptureCutsceneCompletion(scriptName), mutationFence);
        }

        internal static void ApplyRemoteCutscenePersonalItemGrants(
            string scriptName, StoryGrantCutsceneFence capture,
            CutscenePersonalGrantMutationFence mutationFence)
        {
            if (string.IsNullOrEmpty(scriptName) || mutationFence == null)
                return;

            bool allocated = CutscenePersonalGrantMutationFence.RunIfCurrent(
                mutationFence, CaptureCutsceneMutationFence(), () =>
                    ApplyPersonalItemGrants(
                        StoryCatalogRuntime.GetCutscenePersonalItemGrants(scriptName),
                        $"observed cutscene '{scriptName}'",
                        grantFullObserverAllocation: true,
                        isCurrent: () => mutationFence.Matches(
                            CaptureCutsceneMutationFence())));
            if (!allocated || !mutationFence.Matches(CaptureCutsceneMutationFence()))
                return;

            // The host observes a remote completion under its retained session; the
            // event makes that reward campaign state instead of one character's copy.
            if (StoryCatalogRuntime.TryGetCutsceneForScript(scriptName,
                    out StoryCatalogCutscene cutscene))
                StoryGrantLedger.OnCutsceneCompleted(cutscene.cutsceneId, capture);
        }

        internal static CutscenePersonalGrantMutationFence CaptureCutsceneMutationFence()
        {
            MainGame game = MainGame.me;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            GameSave save = game?.save;
            SaveSlotData slot = game?.save_slot;
            object worldRoot = game?.world_root;
            object worldObjects = WorldMap.objs;
            WorldGameObject player = game?.player;
            bool onlineEnabled = online?.IsOnlineCoopEnabled == true;
            bool isHost = online?.IsHost == true;
            WorldGameObject registeredPlayer = online?.IsOnlineCoopEnabled == true
                ? online.LocalPlayerComponent?.wgo
                : null;
            Item personal = player?.data;
            object inventory = personal?.inventory;
            object secondaryInventory = personal?.secondary_inventory;
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            ulong worldGeneration = transport?.ActiveWorldGenerationId ?? 0UL;
            ulong actor = session?.LocalActorSteamId ?? 0UL;
            bool rootsAvailable = game != null && save != null && slot != null &&
                worldRoot != null;
            bool contextCurrent = rootsAvailable && session == null && actor == 0UL;
            if (session != null)
            {
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                contextCurrent = rootsAvailable && lobby?.IsInLobby == true &&
                    lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
                    SteamP2PManager.IsExactCurrentLobbyOwner(
                        new Steamworks.CSteamID(session.HostSteamId)) &&
                    ActorOperationSession.TryGetCurrent(session.LobbyId,
                        session.LocalActorSteamId, session.HostSteamId,
                        out ActorOperationSessionBinding liveSession,
                        out ActorOperationSessionFailure _) &&
                    ReferenceEquals(liveSession, session);
            }
            contextCurrent = contextCurrent &&
                ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game?.save, save) &&
                ReferenceEquals(game?.save_slot, slot) &&
                ReferenceEquals(game?.world_root, worldRoot) &&
                ReferenceEquals(game?.player, player) &&
                ReferenceEquals(player?.data, personal) &&
                ReferenceEquals(personal?.inventory, inventory) &&
                ReferenceEquals(personal?.secondary_inventory, secondaryInventory) &&
                ReferenceEquals(online, OnlineCoopManager.Instance) &&
                onlineEnabled == (online?.IsOnlineCoopEnabled == true) &&
                isHost == (online?.IsHost == true) &&
                ReferenceEquals(registeredPlayer,
                    online?.IsOnlineCoopEnabled == true
                        ? online.LocalPlayerComponent?.wgo
                        : null) &&
                ReferenceEquals(transport, SteamP2PManager.ExistingInstance) &&
                ReferenceEquals(transport?.WorldEntryAdmissionSession, session) &&
                worldGeneration == (transport?.ActiveWorldGenerationId ?? 0UL) &&
                ReferenceEquals(WorldMap.objs, worldObjects);
            return new CutscenePersonalGrantMutationFence(game, save, slot,
                worldRoot, worldObjects, player, registeredPlayer, personal,
                inventory, secondaryInventory, online, transport, session,
                onlineEnabled, isHost, contextCurrent, worldGeneration, actor);
        }

        /// <summary>
        /// Recover cutscene rewards for late joiners and profiles created before
        /// cutscene receipts existed. In a legacy save a present unreceipted item is
        /// treated as the vanilla allocation and an absent item is delivered once.
        /// In a typed campaign only the receipt proves delivery: a character without
        /// it is given the full count however many copies it holds. Once receipted,
        /// later consumption never recreates it.
        /// </summary>
        public static void ReconcileCompletedCutscenePersonalItemGrants()
        {
            StoryCatalogCutscene[] cutscenes =
                StoryCatalogRuntime.GetCutscenesWithPersonalItemGrants();
            Func<bool> sessionCurrent = CaptureCurrentSessionCheck();
            for (int i = 0; i < cutscenes.Length; i++)
            {
                StoryCatalogCutscene cutscene = cutscenes[i];
                if (!IsCutscenePersonalGrantCompletionReached(cutscene))
                    continue;

                string[] scripts = cutscene.triggerScripts ?? new string[0];
                bool active = false;
                for (int j = 0; j < scripts.Length; j++)
                {
                    if (Patches.CutsceneSyncPatches.IsCutsceneSessionActive(
                            scripts[j]))
                    {
                        active = true;
                        break;
                    }
                }
                if (active)
                    continue;

                ApplyPersonalItemGrants(
                    cutscene.personalItemGrants,
                    $"completed cutscene '{cutscene.cutsceneId}'",
                    grantFullObserverAllocation: IsTypedCampaignGame(),
                    isCurrent: sessionCurrent);
            }
        }

        internal static bool IsCutscenePersonalGrantCompletionReached(
            StoryCatalogCutscene cutscene)
        {
            QuestSystem quests = MainGame.me?.save?.quests;
            Item data = ResolveLocalPlayerData();
            if (cutscene == null || quests == null || data == null)
                return false;
            return StoryCatalogRuntime.IsCutsceneLedgerReached(cutscene,
                questId => quests.IsQuestSucced(questId), key => data.GetParam(key, 0f));
        }

        private static bool CompareStoryState(
            float actual,
            string comparison,
            float expected)
            => StoryCatalogRuntime.CompareStoryState(actual, comparison, expected);

        private static void RecordSucceededQuestPersonalItemGrantReceipts(
            string questId,
            Func<bool> isCurrent)
        {
            if (string.IsNullOrEmpty(questId))
                return;

            RecordPersonalItemGrantReceipts(
                StoryCatalogRuntime.GetObserverSuccessPersonalItemGrants(
                    questId),
                $"quest '{questId}'",
                isCurrent);
        }

        private static void RecordPersonalItemGrantReceipts(
            StoryCatalogPersonalItemGrant[] grants,
            string source,
            Func<bool> isCurrent)
        {
            // Fail closed: a missing session check refuses before any receipt write.
            if (isCurrent == null)
                return;
            if (!IsStarterClaimContinuationCurrent(isCurrent))
                return;
            Item data = ResolveLocalPlayerData();
            if (data == null || grants == null ||
                !IsStarterClaimContinuationCurrent(isCurrent))
                return;

            int recorded = 0;
            for (int i = 0; i < grants.Length; i++)
            {
                if (!IsStarterClaimContinuationCurrent(isCurrent))
                    return;
                StoryCatalogPersonalItemGrant grant = grants[i];
                if (grant == null ||
                    data.GetParam(grant.receiptId, 0f) >= 0.5f)
                {
                    continue;
                }

                data.SetParam(grant.receiptId, 1f);
                if (!IsStarterClaimContinuationCurrent(isCurrent))
                    return;
                recorded++;
            }

            if (recorded == 0)
                return;

            PlayerParamSync.Instance?.MarkDirty();
            if (!IsStarterClaimContinuationCurrent(isCurrent))
                return;
            CoopMod.Logger.LogInfo(
                $"[QuestSideEffectSync] Recorded {recorded} vanilla personal " +
                $"grant receipt(s) for {source}");
        }

        private static void ApplySucceededQuestPersonalItemGrants(
            string questId,
            bool grantFullObserverAllocation,
            Func<bool> isCurrent,
            StoryGrantCutsceneFence starterClaimContext = null)
        {
            // Fail closed: every quest-success grant needs its session check.
            if (isCurrent == null)
                return;
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            bool resolved = TryResolveLocalCampaignProjection(out WorldGameObject player);
            if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
            if (coop == null || !coop.IsOnlineCoopEnabled ||
                !resolved || player?.data == null || string.IsNullOrEmpty(questId))
            {
                return;
            }
            bool canDeliver = CanDeliverPersonalRewardSource(questId);
            if (!IsStarterClaimContinuationCurrent(isCurrent) || !canDeliver)
                return;

            StoryCatalogPersonalItemGrant[] grants =
                StoryCatalogRuntime.GetObserverSuccessPersonalItemGrants(
                    questId);
            if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
            var source = StoryCatalogRuntime.GetPersonalRewardSource(questId);
            if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
            if (source != null)
            {
                ApplyClaimedStarterGrants(
                    questId, player, source, grants, isCurrent,
                    starterClaimContext);
                return;
            }
            ApplyPersonalItemGrants(
                grants,
                $"quest '{questId}'",
                grantFullObserverAllocation,
                isCurrent);
        }

        /// <summary>
        /// The native application of one campaign-ledger grant event to the local
        /// character through the same leaf as every catalogued grant; see
        /// <see cref="LedgerGrantApplication"/>. True only when the character then
        /// holds the grant's receipt, so a false is an unresolved outcome.
        /// </summary>
        internal static bool TryApplyLedgerGrant(string producerKey, string receiptId,
            string itemId, int count, Func<bool> isCurrent)
        {
            if (isCurrent == null ||
                !TryResolveLocalCampaignProjection(out WorldGameObject player) ||
                player?.data == null)
                return false;
            Item personal = player.data;
            IReadOnlyList<string> equivalentReceiptIds =
                LedgerGrantApplication.GetEquivalentReceipts(personal, producerKey, receiptId);
            // A ledger event is only delivered inside a typed campaign, where holding
            // copies is no evidence: a character without the receipt (or an equivalent
            // one) is owed the full recorded count, whatever it already holds.
            return LedgerGrantApplication.TryApply(personal, receiptId, itemId, count, isCurrent,
                grant => ApplyPersonalItemGrants(
                    new[] { grant },
                    $"campaign ledger event '{receiptId}'",
                    true,
                    isCurrent),
                equivalentReceiptIds) && ReferenceEquals(player.data, personal);
        }

        private static void ApplyPersonalItemGrants(
            StoryCatalogPersonalItemGrant[] grants,
            string source,
            bool grantFullObserverAllocation,
            Func<bool> isCurrent)
        {
            // Fail closed: a grant without a current-session check is refused.
            if (isCurrent == null)
                return;
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            bool resolved = TryResolveLocalCampaignProjection(out WorldGameObject player);
            if (!IsStarterClaimContinuationCurrent(isCurrent)) return;
            if (coop == null || !coop.IsOnlineCoopEnabled ||
                !resolved || player?.data == null || grants == null)
            {
                return;
            }
            Item personal = player.data;
            List<Item> inventory = personal.inventory;
            List<Item> secondary = personal.secondary_inventory;
            GameSave save = MainGame.me?.save;

            bool TargetCurrent() => IsStarterClaimContinuationCurrent(isCurrent) &&
                ReferenceEquals(MainGame.me?.save, save) &&
                ReferenceEquals(player?.data, personal) &&
                ReferenceEquals(personal.inventory, inventory) &&
                ReferenceEquals(personal.secondary_inventory, secondary);

            for (int i = 0; i < grants.Length; i++)
            {
                if (!TargetCurrent()) return;
                StoryCatalogPersonalItemGrant grant = grants[i];
                if (grant == null)
                {
                    continue;
                }

                int current = personal.GetTotalCount(grant.itemId, true);
                if (!TargetCurrent()) return;
                bool hasReceipt =
                    personal.GetParam(grant.receiptId, 0f) >= 0.5f;
                if (!TargetCurrent()) return;
                bool typedCampaign = IsTypedCampaignGame();
                bool aliasReceiptHeld = !hasReceipt &&
                    LedgerGrantApplication.HoldsShovelProofReceipt(personal, grant.receiptId);
                if (!TargetCurrent()) return;

                // Outside a typed campaign the catch-up amount counts held copies as
                // delivered; inside one only a receipt does, so the shared shovel's
                // other receipt is adopted rather than a second copy given, when that
                // receipt proves delivery (the catalogued one only with a shovel held).
                PersonalGrantAllocationOutcome outcome = PersonalGrantAllocationRule.Decide(
                    hasReceipt, aliasReceiptHeld, typedCampaign,
                    grantFullObserverAllocation, current, grant.count, out int required);
                if (outcome == PersonalGrantAllocationOutcome.ReceiptHeld)
                    continue;
                if (outcome == PersonalGrantAllocationOutcome.AdoptAliasReceipt)
                {
                    if (!TargetCurrent()) return;
                    personal.SetParam(grant.receiptId, 1f);
                    if (!TargetCurrent()) return;
                    PlayerParamSync.Instance?.MarkDirty();
                    if (!TargetCurrent()) return;
                    CoopMod.Logger.LogInfo(
                        $"[QuestSideEffectSync] Adopted the shared reward's other " +
                        $"receipt for '{grant.itemId}' x{grant.count} " +
                        $"({source}) as receipt='{grant.receiptId}'");
                    continue;
                }

                int missing = required - current;
                if (missing > 0)
                {
                    player.AddToInventory(grant.itemId, missing);
                    if (!TargetCurrent()) return;
                    current = personal.GetTotalCount(grant.itemId, true);
                    if (!TargetCurrent()) return;
                }

                if (current < required)
                {
                    CoopMod.Logger.LogWarning(
                        $"[QuestSideEffectSync] Could not deliver personal " +
                        $"prologue grant '{grant.itemId}' x{grant.count} for " +
                        $"{source}; current={current}, " +
                        $"required={required}. It will retry.");
                    continue;
                }

                personal.SetParam(grant.receiptId, 1f);
                if (!TargetCurrent()) return;
                TryEquipPersonalGrant(player, grant.itemId);
                if (!TargetCurrent()) return;
                PlayerParamSync.Instance?.MarkDirty();
                if (!TargetCurrent()) return;
                JoinerProfileManager.NotifyPersonalInventoryChanged(
                    $"story grant {source}:{grant.itemId}");
                if (!TargetCurrent()) return;
                CoopMod.Logger.LogInfo(
                    $"[QuestSideEffectSync] Confirmed personal grant " +
                    $"'{grant.itemId}' x{grant.count} for {source} " +
                    $"receipt='{grant.receiptId}'");
                if (!TargetCurrent()) return;
            }
        }

        internal static bool TryPreparePersonalRewardContainerForMove(
            WorldGameObject chest,
            out string reason)
        {
            reason = string.Empty;
            if (chest?.data == null ||
                !StoryCatalogRuntime.TryGetPersonalRewardSourceForContainer(
                    chest.custom_tag,
                    out string questId,
                    out StoryCatalogPersonalRewardSource source,
                    out StoryCatalogPersonalItemGrant[] grants))
            {
                return true;
            }

            if (IsPersonalRewardSourceResolved(chest, source))
                return true;

            OnlineCoopManager coop = OnlineCoopManager.Instance;
            if (coop == null || !coop.IsOnlineCoopEnabled || !coop.IsHost)
            {
                reason = "waiting for the host to convert the personal reward source";
                return false;
            }

            reason = "take a starter item to claim the party's tools";
            return false;
        }

        private static void ReconcilePersonalRewardSourceContainer(string questId)
        {
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            StoryCatalogPersonalRewardSource source =
                StoryCatalogRuntime.GetPersonalRewardSource(questId);
            if (source == null || coop == null || !coop.IsOnlineCoopEnabled ||
                !coop.IsHost)
            {
                return;
            }

            QuestSystem quests = MainGame.me?.save?.quests;
            if (quests == null || !quests.IsQuestSucced(questId))
                return;

            WorldGameObject chest = FindPersonalRewardSourceContainer(source);
            if (chest?.data == null)
                return;
            StoryCatalogPersonalItemGrant[] grants =
                StoryCatalogRuntime.GetObserverSuccessPersonalItemGrants(questId);
            if (TryRefillStarterSource(chest, source, grants) ||
                IsPersonalRewardSourceResolved(chest, source))
            {
                return;
            }

            // Opening the native trunk completes its hidden interaction quest.
            // That is not consent to collect its contents. Only migrate the old
            // partially-resolved marker here; fresh sources await an explicit Take.
            if (Mathf.Abs(chest.data.GetParam(source.conversionMarker, 0f) -
                    PersonalRewardSourceLegacyAmbiguous) >= 0.0001f)
                return;

            ResolvePersonalRewardSourceContainer(
                questId,
                chest,
                source,
                grants);
        }

        /// <summary>
        /// Host only. A trunk that was emptied, or partly emptied, under the old
        /// one-set-for-the-party rule gets its whole set back once, so a player
        /// who never got theirs can take it (user decision 12-06). Only a trunk
        /// that holds nothing but untouched set items is changed. The old shared
        /// counts are cleared; a character that already holds its tools keeps
        /// them, and its receipts count as its claim. True when the set was put
        /// back.
        /// </summary>
        private static bool TryRefillStarterSource(WorldGameObject chest,
            StoryCatalogPersonalRewardSource source, StoryCatalogPersonalItemGrant[] grants)
        {
            if (!IsOnlineHostAuthority() || chest?.data == null || source == null)
                return false;
            Item container = chest.data;
            float state = container.GetParam(source.conversionMarker, 0f);
            bool completedByOldRule = Math.Abs(state - IndividualStarterSourceComplete) < 0.0001f;
            if (!completedByOldRule && Math.Abs(state) >= 0.0001f)
                return false;
            if (grants == null || grants.Length == 0)
                return false;

            bool oldClaims = completedByOldRule;
            var setCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < grants.Length; i++)
            {
                StoryCatalogPersonalItemGrant grant = grants[i];
                if (grant == null || string.IsNullOrEmpty(grant.itemId) || grant.count <= 0)
                    return false;
                if (container.GetParam(StarterClaimKey(source, grant), 0f) > 0f)
                    oldClaims = true;
                setCounts.TryGetValue(grant.itemId, out int current);
                setCounts[grant.itemId] = current + grant.count;
            }
            if (!oldClaims || !IsItemListEmpty(container.secondary_inventory) ||
                container.inventory == null)
                return false;

            var held = new Dictionary<string, Item>(StringComparer.Ordinal);
            foreach (Item item in container.inventory)
            {
                if (item == null || item.IsEmpty())
                    continue;
                if (!setCounts.TryGetValue(item.id, out int setCount) ||
                    held.ContainsKey(item.id) || item.value > setCount ||
                    !IsUntouchedSeedItem(item))
                    return false;
                held[item.id] = item;
            }

            foreach (KeyValuePair<string, int> entry in setCounts)
            {
                string itemId = entry.Key;
                int setCount = entry.Value;
                if (held.TryGetValue(itemId, out Item item))
                    item.value = setCount;
                else
                    container.inventory.Add(new Item(itemId, setCount));
            }
            for (int i = 0; i < grants.Length; i++)
                container.SetParam(StarterClaimKey(source, grants[i]), 0f);
            container.SetParam(source.conversionMarker, 0f);
            InventorySync.Instance?.PublishAuthoritativeContainerState(chest,
                "starter set put back for each player");
            CoopMod.Logger.LogInfo("[QuestSideEffectSync] Put the starter set back in '" +
                source.containerCustomTag + "' so each player can take their own");
            return true;
        }

        internal static void ReconcilePersonalRewardSourceAfterRemoteQuestState(
            string questId)
        {
            // QuestSync deliberately applies observer side effects before it writes
            // the terminal quest state. Retry only the source conversion after that
            // state is durable so a client-initiated grave-tools quest cannot leave
            // the host's chest permanently unresolved.
            ReconcilePersonalRewardSourceContainer(questId);
        }

        private static WorldGameObject FindPersonalRewardSourceContainer(
            StoryCatalogPersonalRewardSource source)
        {
            if (source == null || string.IsNullOrEmpty(source.containerCustomTag))
                return null;

            try
            {
                WorldGameObject byTag =
                    WorldMap.GetWorldGameObjectByCustomTag(
                        source.containerCustomTag,
                        true);
                if (byTag != null)
                    return byTag;
            }
            catch
            {
                // The registry fallback below also covers zones that are still
                // completing their load when profile reconciliation runs.
            }

            List<WorldGameObject> objects =
                WGORegistry.Instance?.SnapshotAll() ??
                MainGame.me?.GetListOfWorldObjects();
            if (objects == null)
                return null;

            for (int i = 0; i < objects.Count; i++)
            {
                WorldGameObject candidate = objects[i];
                if (candidate != null &&
                    string.Equals(
                        candidate.custom_tag,
                        source.containerCustomTag,
                        StringComparison.Ordinal))
                {
                    return candidate;
                }
            }

            return null;
        }

        private static bool IsPersonalRewardSourceResolved(
            WorldGameObject chest,
            StoryCatalogPersonalRewardSource source)
        {
            if (chest?.data == null || source == null)
                return false;

            float state = chest.data.GetParam(source.conversionMarker, 0f);
            return state >= 0.5f &&
                   Mathf.Abs(
                       state - PersonalRewardSourceLegacyAmbiguous) >= 0.0001f;
        }

        private static void ResolvePersonalRewardSourceContainer(
            string questId,
            WorldGameObject chest,
            StoryCatalogPersonalRewardSource source,
            StoryCatalogPersonalItemGrant[] grants)
        {
            // Starter-chest conversion is host-only. A client receives the marker and
            // the chest's items from the host's inventory snapshot instead.
            if (!IsOnlineHostAuthority())
                return;
            if (chest?.data == null || source == null ||
                IsPersonalRewardSourceResolved(chest, source) ||
                !string.Equals(
                    source.conversionMode,
                    StoryCatalogRuntime.ConsumeExactUntouchedSeed,
                    StringComparison.Ordinal))
            {
                return;
            }

            float previousResolution = chest.data.GetParam(
                source.conversionMarker,
                0f);
            bool migratingLegacyAmbiguous = Mathf.Abs(
                previousResolution -
                PersonalRewardSourceLegacyAmbiguous) < 0.0001f;
            bool exactSeed = IsExactUntouchedSeed(chest.data, grants);
            bool empty = IsItemListEmpty(chest.data.inventory) &&
                         IsItemListEmpty(chest.data.secondary_inventory);
            int sanitizedSeedCount = 0;
            if (exactSeed)
            {
                sanitizedSeedCount = GetCatalogGrantItemCount(grants);
                chest.data.inventory.Clear();
            }
            else if (!empty)
                sanitizedSeedCount = RemovePristineCatalogSeedItems(
                    chest.data,
                    grants);

            // Version 1 used state 2 for a mixed/partial source and then treated it
            // as terminal. That left every recognizable seed item withdrawable in
            // addition to the receipt-backed grants. State 3 records the one-time
            // conservative migration: remove at most the catalogued quantity of
            // pristine, top-level seed items while retaining unrelated, modified,
            // nested, and surplus contents as player property.
            float resolution = exactSeed || empty
                ? (migratingLegacyAmbiguous
                    ? PersonalRewardSourceSanitized
                    : PersonalRewardSourceConverted)
                : PersonalRewardSourceSanitized;
            chest.data.SetParam(source.conversionMarker, resolution);

            try
            {
                chest.Redraw(true);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug(
                    $"[QuestSideEffectSync] Could not redraw personal reward " +
                    $"source '{source.containerCustomTag}': {ex.Message}");
            }

            InventorySync.Instance?.PublishAuthoritativeContainerState(
                chest,
                $"personal reward source for quest '{questId}'");

            if (migratingLegacyAmbiguous)
            {
                CoopMod.Logger.LogInfo(
                    $"[QuestSideEffectSync] Migrated legacy ambiguous personal " +
                    $"reward source '{source.containerCustomTag}' for quest " +
                    $"'{questId}'; removed {sanitizedSeedCount} recognizable " +
                    "catalog seed item(s) and preserved all other contents");
            }
            else if (exactSeed)
            {
                CoopMod.Logger.LogInfo(
                    $"[QuestSideEffectSync] Converted exact untouched container " +
                    $"seed '{source.containerCustomTag}' into receipt-backed " +
                    $"personal grants for quest '{questId}'");
            }
            else if (empty)
            {
                CoopMod.Logger.LogInfo(
                    $"[QuestSideEffectSync] Marked empty legacy personal reward " +
                    $"source '{source.containerCustomTag}' resolved for quest " +
                    $"'{questId}'");
            }
            else
            {
                CoopMod.Logger.LogInfo(
                    $"[QuestSideEffectSync] Sanitized mixed personal reward " +
                    $"source '{source.containerCustomTag}' for " +
                    $"quest '{questId}'; removed {sanitizedSeedCount} recognizable " +
                    "catalog seed item(s) and preserved all other contents");
            }
        }

        private static int GetCatalogGrantItemCount(
            StoryCatalogPersonalItemGrant[] grants)
        {
            if (grants == null)
                return 0;

            long total = 0L;
            for (int i = 0; i < grants.Length; i++)
            {
                if (grants[i] != null && grants[i].count > 0)
                    total += grants[i].count;
            }
            return total >= int.MaxValue ? int.MaxValue : (int)total;
        }

        private static int RemovePristineCatalogSeedItems(
            Item container,
            StoryCatalogPersonalItemGrant[] grants)
        {
            // Host-only, like its caller: a client never removes starter-chest items.
            if (!IsOnlineHostAuthority())
                return 0;
            if (container?.inventory == null || grants == null ||
                grants.Length == 0)
            {
                return 0;
            }

            var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < grants.Length; i++)
            {
                StoryCatalogPersonalItemGrant grant = grants[i];
                if (grant == null || string.IsNullOrEmpty(grant.itemId) ||
                    grant.count <= 0)
                {
                    continue;
                }

                remaining.TryGetValue(grant.itemId, out int current);
                remaining[grant.itemId] = current + grant.count;
            }

            int removed = 0;
            for (int i = container.inventory.Count - 1; i >= 0; i--)
            {
                Item item = container.inventory[i];
                if (item == null || item.IsEmpty() ||
                    !remaining.TryGetValue(item.id, out int count) ||
                    count <= 0 || !IsUntouchedSeedItem(item))
                {
                    continue;
                }

                int take = Math.Min(item.value, count);
                if (take <= 0)
                    continue;

                if (take >= item.value)
                    container.inventory.RemoveAt(i);
                else
                    item.value -= take;

                remaining[item.id] = count - take;
                removed += take;
            }

            return removed;
        }

        private static bool IsExactUntouchedSeed(
            Item container,
            StoryCatalogPersonalItemGrant[] grants)
        {
            if (container == null || grants == null || grants.Length == 0 ||
                !IsItemListEmpty(container.secondary_inventory))
            {
                return false;
            }

            var expected = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < grants.Length; i++)
            {
                StoryCatalogPersonalItemGrant grant = grants[i];
                if (grant == null || string.IsNullOrEmpty(grant.itemId) ||
                    grant.count <= 0)
                {
                    return false;
                }

                expected.TryGetValue(grant.itemId, out int current);
                expected[grant.itemId] = current + grant.count;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            int nonEmptyCount = 0;
            List<Item> items = container.inventory;
            if (items == null)
                return false;

            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null || item.IsEmpty())
                    continue;

                nonEmptyCount++;
                if (!expected.TryGetValue(item.id, out int expectedCount) ||
                    !seen.Add(item.id) || item.value != expectedCount ||
                    !IsUntouchedSeedItem(item))
                {
                    return false;
                }
            }

            return nonEmptyCount == expected.Count && seen.Count == expected.Count;
        }

        private static bool IsUntouchedSeedItem(Item item)
        {
            if (item == null || item.IsEmpty() || item.is_unique ||
                item.linked_id != -1 || item.worker_unique_id != -1L ||
                item.equipped_as != ItemDefinition.EquipmentType.None ||
                !string.IsNullOrEmpty(item.drop_zone_id) ||
                !string.IsNullOrEmpty(item.sub_name) ||
                Mathf.Abs(item.durability - 1f) > 0.0001f ||
                Mathf.Abs(item.hp) > 0.0001f ||
                Mathf.Abs(item.progress) > 0.0001f ||
                Mathf.Abs(item.money) > 0.0001f ||
                (item.multiquality_items != null &&
                 item.multiquality_items.Count > 0) ||
                !IsItemListEmpty(item.inventory) ||
                !IsItemListEmpty(item.secondary_inventory))
            {
                return false;
            }

            GameRes itemParams = item.GetParams();
            return itemParams == null || itemParams.Types.Count == 0;
        }

        private static bool IsItemListEmpty(List<Item> items)
        {
            if (items == null)
                return true;

            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] != null && !items[i].IsEmpty())
                    return false;
            }

            return true;
        }

        private static void RunGlobalFlowScript(string scriptName)
        {
            if (MainGame.me == null)
            {
                CoopMod.Logger.LogWarning($"[QuestSideEffectSync] Cannot run '{scriptName}' - game unavailable");
                return;
            }

            CustomFlowScript script = GS.RunFlowScript(scriptName, null);
            if (script == null)
            {
                CoopMod.Logger.LogWarning(
                    $"[QuestSideEffectSync] Global FlowScript '{scriptName}' was not found");
                return;
            }
            // Its nodes run on a later frame, so the mark is set on the instance now (note FD).
            ObserverReplayMarks.RegisterReplay(script, "quest success global script");

            CoopMod.Logger.LogInfo($"[QuestSideEffectSync] Ran global FlowScript '{scriptName}'");
        }
    }
}
