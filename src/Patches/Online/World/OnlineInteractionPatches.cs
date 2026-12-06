using HarmonyLib;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Patches for interaction handling in online multiplayer.
    /// Prevents remote players from triggering interaction highlights (the "E" prompt).
    /// Only the local player should see and interact with nearby objects.
    /// </summary>
    [HarmonyPatch]
    public static partial class OnlineInteractionPatches
    {
        private static readonly HashSet<string> SuppressedTeleportQuestKeysLogged = new HashSet<string>();
        private const string FirstMorgueExitQuest =
            "go_to_graveyard_and_talk_with_skull";
        private const string FirstMorgueExitTeleportTag = "tp_mortuary_a";
        private static float partyMorgueExitCheckUntil;
        private static float partyMorgueExitRefusalLoggedFor;

        /// <summary>
        /// The vanilla house door flow is sensitive to quest checks that run before the Teleport
        /// FlowScript starts. In online co-op, the other player's earlier exit can leave the local
        /// house tutorial quest ready to finish; consuming it on interact_teleport_inside makes the
        /// Teleport graph terminate before it reaches Flow_TeleportToWGO.
        ///
        /// Let the Teleport flow run first. It still calls the tp_* key quest after it has resolved
        /// the destination, so tutorial progression is preserved without trapping the second player.
        /// </summary>
        [HarmonyPatch(typeof(QuestSystem), "CheckKeyQuests")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        public static bool CheckKeyQuests_Prefix(string key, ref bool __result)
        {
            if (!ShouldSuppressOnlineTeleportInteractionQuest(key))
                return true;

            __result = false;
            if (SuppressedTeleportQuestKeysLogged.Add(key ?? string.Empty))
            {
                CoopMod.Logger.LogInfo($"[OnlineInteraction] Suppressed early teleport interaction quest '{key}' in online co-op");
            }

            return false;
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.Interact))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        public static void WorldGameObject_Interact_Prefix(WorldGameObject __instance, WorldGameObject other_obj, bool interaction_start)
        {
            if (!interaction_start || !IsOnlineLocalPlayer(other_obj))
                return;
            if (!IsInsideTeleport(__instance))
            {
                // A lock lifted for an exit whose teleport never reported back
                // is put back before any other use, the outside door included.
                RestorePassThroughTeleportLock("before using '" + __instance?.custom_tag + "' after leaving");
                return;
            }

            if (IsFirstMorgueExit(__instance))
            {
                // The Teleport FlowScript evaluates Flow_GetOverhead synchronously
                // after Interact. Limit party-aware overhead redirection to this
                // one gate so other body and inventory checks remain player-local.
                partyMorgueExitCheckUntil =
                    Time.realtimeSinceStartup + 1f;
            }

            float lockTp = other_obj.data.GetParam("lock_tp", 0f);
            if (lockTp <= 0.5f)
                return;

            LiftTeleportLockForExit(other_obj.data, __instance.custom_tag);
        }

        /// <summary>
        /// The first morgue exit uses Flow_GetOverhead, which always asks the local
        /// player for a carried body. In shared progression, another player may have
        /// already carried that body outside. During this specific exit evaluation,
        /// let the flow observe the party's body without copying or transferring it.
        /// </summary>
        [HarmonyPatch(typeof(BaseCharacterComponent), "GetOverheadItem")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        public static void GetOverheadItem_Postfix(
            BaseCharacterComponent __instance,
            ref Item __result)
        {
            if (__result != null ||
                Time.realtimeSinceStartup > partyMorgueExitCheckUntil ||
                __instance == null ||
                __instance != MainGame.me?.player_char)
            {
                return;
            }

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return;

            if (TryGetRemoteCarriedBody(onlineCoop, out Item remoteBody))
            {
                __result = remoteBody;
                CoopMod.Logger.LogInfo(
                    "[OnlineInteraction] First morgue exit accepted the body carried by another player");
                return;
            }

            QuestSystem quests = MainGame.me?.save?.quests;
            if (quests == null ||
                (!quests.IsQuestCurrent(FirstMorgueExitQuest) &&
                 !quests.IsQuestSucced(FirstMorgueExitQuest)))
            {
                // Once per exit attempt: shows the check ran and found no corpse.
                if (partyMorgueExitRefusalLoggedFor != partyMorgueExitCheckUntil)
                {
                    partyMorgueExitRefusalLoggedFor = partyMorgueExitCheckUntil;
                    CoopMod.Logger.LogInfo(
                        "[OnlineInteraction] First morgue exit: no player is carrying the corpse");
                }
                return;
            }

            // This item is only a read-only Flow_GetOverhead result. It is never
            // placed in the local inventory or assigned as the local overhead item.
            __result = new Item("body", 1);
            CoopMod.Logger.LogInfo(
                "[OnlineInteraction] First morgue exit accepted shared quest proof that the corpse already left");
        }

        private static bool ShouldSuppressOnlineTeleportInteractionQuest(string key)
        {
            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return false;

            return !string.IsNullOrEmpty(key)
                && key.StartsWith("interact_teleport_inside", System.StringComparison.Ordinal);
        }

        private static bool IsOnlineLocalPlayer(WorldGameObject wgo)
        {
            var onlineCoop = OnlineCoopManager.Instance;
            return onlineCoop != null
                && onlineCoop.IsOnlineCoopEnabled
                && wgo != null
                && wgo.is_player
                && MainGame.me?.player == wgo;
        }

        private static bool IsInsideTeleport(WorldGameObject wgo)
        {
            return wgo != null
                && string.Equals(wgo.obj_id, "teleport_inside", System.StringComparison.Ordinal);
        }

        private static bool IsFirstMorgueExit(WorldGameObject wgo)
        {
            return IsInsideTeleport(wgo) &&
                   !string.IsNullOrEmpty(wgo.custom_tag) &&
                   wgo.custom_tag.StartsWith(
                       FirstMorgueExitTeleportTag,
                       System.StringComparison.Ordinal);
        }

        private static bool TryGetRemoteCarriedBody(
            OnlineCoopManager onlineCoop,
            out Item body)
        {
            body = null;
            List<KeyValuePair<Steamworks.CSteamID, PlayerComponent>> remotes =
                onlineCoop.GetRemotePlayersSnapshot();
            for (int i = 0; i < remotes.Count; i++)
            {
                BaseCharacterComponent character =
                    remotes[i].Value?.wgo?.components?.character;
                Item overhead = character?.GetOverheadItem();
                if (IsBody(overhead))
                {
                    body = overhead;
                    return true;
                }

                // Another player's carried corpse is only shown on their
                // character here (kept out of the native carried-item slot),
                // so the native call above always came back empty for it.
                if (OnlineCoopManager.TryGetSessionActorCarriedItem(
                        character, out Item shown) && IsBody(shown))
                {
                    // A fresh read-only item for the flow's name check; the
                    // shown copy itself is never handed to native code.
                    body = new Item(shown.id, 1);
                    return true;
                }
            }

            return false;
        }

        private static bool IsBody(Item item)
        {
            if (item == null)
                return false;

            try
            {
                return string.Equals(
                           item.id,
                           "body",
                           System.StringComparison.Ordinal) ||
                       item.definition?.type ==
                           ItemDefinition.ItemType.Body;
            }
            catch
            {
                return false;
            }
        }

    }

    /// <summary>
    /// Keeps vanilla's single-character SleepGUI presentation, but makes its time
    /// acceleration and wake-up lifecycle party-coordinated in online sessions.
    /// </summary>
    [HarmonyPatch]
    public static class OnlineSleepSyncPatches
    {
        private static bool manualWakeRequested;
        // True only while the native SleepGUI.Update body runs, the one place
        // that credits a sleeper's energy and hp.
        private static bool inNativeSleepUpdate;
        private static readonly SleepRecoveryLedger recoveryLedger =
            new SleepRecoveryLedger();

        [HarmonyPatch(typeof(SleepGUI), nameof(SleepGUI.Open))]
        [HarmonyPrefix]
        public static void SleepOpen_Prefix(
            ref GJCommons.VoidDelegate on_appeared,
            ref GJCommons.VoidDelegate on_wake_up,
            ref GJCommons.VoidDelegate on_after_save)
        {
            GJCommons.VoidDelegate originalAppeared = on_appeared;
            on_appeared = delegate
            {
                GameTimeSync.Instance?.NotifyLocalSleepStarted();
                originalAppeared.TryInvoke();
            };

            GJCommons.VoidDelegate originalWakeUp = on_wake_up;
            on_wake_up = delegate
            {
                GameTimeSync sync = GameTimeSync.Instance;
                if (sync != null)
                    sync.CompleteLocalWakeTransition(originalWakeUp);
                else
                    originalWakeUp.TryInvoke();
            };

            GJCommons.VoidDelegate originalAfterSave = on_after_save;
            on_after_save = delegate
            {
                GameTimeSync sync = GameTimeSync.Instance;
                if (sync?.ShouldSuppressLocalFirstSleepWakeSetup == true)
                {
                    CoopMod.Logger.LogInfo(
                        "[SleepSync] Suppressed duplicate non-host Yorick " +
                        "wake setup during synchronized party wake");
                    return;
                }

                originalAfterSave.TryInvoke();
            };
        }

        [HarmonyPatch(typeof(SleepGUI), nameof(SleepGUI.Update))]
        [HarmonyPrefix]
        public static void SleepUpdate_Prefix()
        {
            GameTimeSync sync = GameTimeSync.Instance;
            inNativeSleepUpdate = true;

            if (sync?.IsLocalSleeping == true &&
                LazyInput.GetKeyDown(GameKey.Interaction))
            {
                manualWakeRequested = true;
            }
        }

        [HarmonyPatch(typeof(SleepGUI), nameof(SleepGUI.Update))]
        [HarmonyPostfix]
        public static void SleepUpdate_Postfix()
        {
            inNativeSleepUpdate = false;
        }

        [HarmonyPatch(typeof(SleepGUI), nameof(SleepGUI.Update))]
        [HarmonyFinalizer]
        public static System.Exception SleepUpdate_Finalizer(System.Exception __exception)
        {
            inNativeSleepUpdate = false;
            return __exception;
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.energy), MethodType.Setter)]
        [HarmonyPrefix]
        public static bool PlayerEnergySet_Prefix(WorldGameObject __instance, float value)
        {
            return value <= __instance.energy || AdmitsSleepRecoveryGain(__instance, "energy");
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.hp), MethodType.Setter)]
        [HarmonyPrefix]
        public static bool PlayerHpSet_Prefix(WorldGameObject __instance, float value)
        {
            return value <= __instance.hp || AdmitsSleepRecoveryGain(__instance, "hp");
        }

        /// <summary>
        /// Gates one stat gain made by the native sleep loop. Only the local
        /// player's own character, while asleep, is a personal recovery; its gain
        /// is held if the ledger already credited this stat on this frame of this
        /// sleep session. Every other gain, including remote sync, passes unchanged.
        /// </summary>
        private static bool AdmitsSleepRecoveryGain(WorldGameObject target, string stat)
        {
            if (!inNativeSleepUpdate)
                return true;

            GameTimeSync sync = GameTimeSync.Instance;
            bool targetIsLocal = target != null && target == MainGame.me?.player;
            RecoveryRate rate = SleepRecoveryPolicy.PersonalRecoveryRate(
                targetIsLocal,
                sync?.IsLocalSleeping == true,
                sync?.IsFastForwardAuthorized == true);
            if (rate == RecoveryRate.None)
                return true;

            ulong steamId = SteamUser.GetSteamID().m_SteamID;
            bool ledgerAdmits = recoveryLedger.TryAdmit(
                steamId == 0 ? null : steamId.ToString(),
                sync.LocalSleepSessionId,
                stat,
                Time.frameCount);
            return SleepRecoveryPolicy.AdmitsGain(rate, ledgerAdmits);
        }

        [HarmonyPatch(typeof(SleepGUI), "OnPressedBack")]
        [HarmonyPrefix]
        public static void SleepBack_Prefix()
        {
            if (GameTimeSync.Instance?.IsLocalSleeping == true)
                manualWakeRequested = true;
        }

        [HarmonyPatch(typeof(SleepGUI), "WakeUp")]
        [HarmonyPrefix]
        public static bool SleepWakeUp_Prefix()
        {
            GameTimeSync sync = GameTimeSync.Instance;
            bool manualWake = manualWakeRequested;
            manualWakeRequested = false;
            return sync == null || sync.HandleLocalWakeAttempt(manualWake);
        }
    }
}
