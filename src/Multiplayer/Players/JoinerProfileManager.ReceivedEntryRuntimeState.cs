using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager : MonoBehaviour
    {
        private const int FormatVersion = 20;
        private const float ApplyPollTimeoutSeconds = 120f;
        private const float ApplyPollIntervalSeconds = 0.25f;
        private const int MaxProfileItems = 1024;
        private const int MaxProfileBuffs = 64;
        private const int MaxProfileStoryReceipts = 128;
        private const int MaxProfileParameters =
            PersonalCharacterParameters.MaxParameters;
        private const int MaxProfileItemTreeNodes = 8192;
        private const int MaxProfileItemTreeDepth = 32;
        private const int MaxSerializedItemDepth = 4;
        private const int MaxPreparedItemValue = 1000000000;
        private const int MaxPreparedItemMultiqualityEntries = 64;
        private const int MaxPreparedItemTextLength = 256;
        private const int MaxPreparedItemExpressionLength = 4096;
        private const int MaxCharacterStat = 10000;
        private const float MaxPersonalScalarMagnitude =
            PersonalCharacterParameters.MaxScalarMagnitude;
        private const float MaxTiredness = 10000f;
        private const float MaxPositionMagnitude = 1000000f;
        private const long MaxProfileBytes = 16L * 1024L * 1024L;
        private const long MaxProfileStorageBytes =
            16L * 1024L * 1024L + 16L * 1024L * 1024L + 64L;
        private const int MaxLineageDiagnosticProfiles = 32;
        private const BindingFlags SerializedPrivateFieldFlags =
            BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo GameResTypesField =
            typeof(GameRes).GetField("_res_type", SerializedPrivateFieldFlags);
        private static readonly FieldInfo GameResValuesField =
            typeof(GameRes).GetField("_res_v", SerializedPrivateFieldFlags);
        private static readonly FieldInfo GameResHealthField =
            typeof(GameRes).GetField("_hp", SerializedPrivateFieldFlags);
        private static readonly FieldInfo GameResProgressField =
            typeof(GameRes).GetField("_progress", SerializedPrivateFieldFlags);
        private static readonly FieldInfo GameResMoneyField =
            typeof(GameRes).GetField("_money", SerializedPrivateFieldFlags);
        private static readonly FieldInfo GameResDurabilityField =
            typeof(GameRes).GetField("_durability", SerializedPrivateFieldFlags);
        private static readonly FieldInfo SmartExpressionTextField =
            typeof(SmartExpression).GetField(
                "_expression",
                SerializedPrivateFieldFlags);
        private static readonly FieldInfo SmartExpressionSimplifiedField =
            typeof(SmartExpression).GetField(
                "_simplified",
                SerializedPrivateFieldFlags);
        private static readonly FieldInfo SmartExpressionFloatField =
            typeof(SmartExpression).GetField(
                "_simpified_float",
                SerializedPrivateFieldFlags);
        private static JoinerProfileManager _instance;
        public static JoinerProfileManager Instance => _instance;

        private bool appliedThisSession;

        /// <summary>
        /// Ordinary-return hook declared here because every reduced test project
        /// links this partial. The shipped manager implements it beside the
        /// profile claim writer; with no implementation the call is removed and
        /// the previous fixed refusal applies unchanged.
        /// </summary>
        partial void TryAdmitReturningCharacterAtLocalReplica(string prefix,
            string normalizedHash, SteamIdCharacterHandle handle,
            CharacterHandleContinuation characterContinuation, object sessionToken,
            Func<bool> isCurrent, ref bool admitted, ref JoinerProfile admittedProfile,
            ref string refusal);

        private bool wasJoinerSessionActive;
        private Coroutine applyCoroutine;
        private string activeSaveHash = string.Empty;
        private int activeWorldSeed = -1;
        private JoinerProfile pendingLoadProfile;
        private FrozenCampaignCharacterCapsule activeSourceCapsuleCustody;
        private SteamIdCharacterHandle pendingCharacterHandle;
        private CharacterHandleContinuation pendingCharacterContinuation;
        private bool pendingProfileInstalledBeforeSpawn;
        private bool nativeNewGameCharacterArmed;
        private bool rejectedPreparedLoad;
        private INativeTypedHostInstallAdmission pendingNativeTypedHostActivationEntry;
        // Serializes the earliest host-only existing-save preparation with
        // native entry capture. The private object is only a reentrancy fence;
        // it does not itself grant install or activation authority.
        private object nativeTypedHostStartupPreparationLease;
        private CharacterIdentificationColor storedIdentificationColor;
        internal bool TryGetStoredIdentificationColor(
            out CharacterIdentificationColor color)
        {
            color = storedIdentificationColor;
            return color != null;
        }

        /// <summary>
        /// Records the host's canonical assignment for this character. The value is
        /// captured by the next profile commit; an assignment never mutates the
        /// live character or the host campaign by itself.
        /// </summary>
        internal void ApplyAssignedIdentificationColor(
            CharacterIdentificationColor color)
        {
            if (color == null)
                return;
            storedIdentificationColor = color;
        }

        private static CharacterIdentificationColor CurrentStoredIdentificationColor
        {
            get { return _instance != null ? _instance.storedIdentificationColor : null; }
        }
        private void MarkAppliedForSession()
        {
            appliedThisSession = true;
        }
        private static bool EnsureRecordManifestCoverage()
        {
            return StateFieldRecordGuard.EnsureCoverage(
                       StateFieldManifest.CharacterProfilePayloadId,
                       typeof(JoinerProfile)) &&
                   StateFieldRecordGuard.EnsureCoverage(
                       StateFieldManifest.PlayerGameResPayloadId,
                       typeof(GameRes)) &&
                   CampaignSaveFieldBoundary.EnsureCoverage() &&
                   PersonalBuffFieldBoundary.EnsureCoverage(typeof(PlayerBuff)) &&
                   NativeItemStateBoundary.EnsureCoverage(
                       ItemOwnershipContext.SteamIdCharacterState);
        }

        private static bool EnsurePlayerRootManifestCoverage(Item data, GameSave save)
        {
            return data != null && data.GetParams() != null &&
                   CampaignSaveFieldBoundary.EnsureCoverage(save) &&
                   NativeItemStateBoundary.EnsureCoverage(
                       ItemOwnershipContext.SteamIdCharacterState,
                       data.GetType(), data.GetParams().GetType(), out _);
        }

        private static bool IsEnabled()
        {
            return SessionAuthorityConfig.EnableJoinerProfilePersistence;
        }

        private static bool IsJoinerSessionActive()
        {
            var onlineCoop = OnlineCoopManager.Instance;
            return onlineCoop != null && onlineCoop.IsOnlineCoopEnabled &&
                   !onlineCoop.IsHost;
        }

        private static bool IsJoinerLoadContext()
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby?.IsInLobby != true || lobby.IsHost)
                return false;

            CSteamID owner = lobby.GetLobbyOwner();
            if (owner == CSteamID.Nil)
                return false;

            return !SteamManager.Initialized || owner != SteamUser.GetSteamID();
        }

        private static bool IsPlayerReady()
        {
            return MainGame.game_started && MainGame.me?.save != null &&
                   SteamIdCharacterResolver.TryResolveLocal(
                       out SteamIdCharacterHandle handle,
                       out CharacterHandleFailure _) &&
                   SteamIdCharacterResolver.TryResolveLocalWorldObject(
                       handle,
                       out WorldGameObject _,
                       out CharacterHandleFailure _);
        }
        private static string ShortHash(string hash)
        {
            return string.IsNullOrEmpty(hash)
                ? "missing"
                : hash.Substring(0, Math.Min(12, hash.Length)) + "...";
        }

        private static void RefreshPersonalStateUi()
        {
            try
            {
                if (GUIElements.me?.buffs != null)
                    GUIElements.me.buffs.Redraw();

                if (GUIElements.me?.hud != null)
                {
                    GUIElements.me.hud.Redraw();
                    GUIElements.me.hud.Update();
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[JoinerProfile] Failed to redraw personal-state UI: {ex.Message}");
            }
        }

        private static string DescribeLiveInventory(WorldGameObject player)
        {
            List<Item> inventory = player?.data?.inventory;
            if (inventory == null || inventory.Count == 0)
                return "empty";

            const int maximumEntries = 12;
            var entries = new List<string>(Math.Min(inventory.Count, maximumEntries));
            for (int i = 0; i < inventory.Count && entries.Count < maximumEntries; i++)
            {
                Item item = inventory[i];
                if (item == null || string.IsNullOrEmpty(item.id) || item.value <= 0)
                    continue;

                entries.Add($"{item.id}x{item.value}");
            }

            if (entries.Count == 0)
                return "empty";
            if (inventory.Count > maximumEntries)
                entries.Add("...");
            return string.Join(",", entries.ToArray());
        }

    }
}
