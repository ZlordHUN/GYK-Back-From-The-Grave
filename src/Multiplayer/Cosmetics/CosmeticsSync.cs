using System;
using System.Collections.Generic;
using UnityEngine;
using Steamworks;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Manages player cosmetics synchronization between players.
    /// Stores local player cosmetics and applies remote player cosmetics.
    /// </summary>
    public partial class CosmeticsSync : SyncBehaviour
    {
        public const int SavedPresetSlotCount = 6;

        public static CosmeticsSync Instance => GetInstance<CosmeticsSync>();

        private PlayerCosmetics _localCosmetics;
        private PlayerCosmeticsDriver _localDriver;
        private readonly HashSet<ulong> loadingExpectedPeers = new HashSet<ulong>();
        private readonly List<int>[] recentColors =
        {
            new List<int>(),
            new List<int>(),
            new List<int>(),
            new List<int>(),
            new List<int>(),
        };
        private readonly PlayerCosmetics[] savedPresetSlots =
            new PlayerCosmetics[SavedPresetSlotCount];
        private float _nextLocalDriverCheck;
        private float nextLoadingSynchronizationRetryAt;
        private bool loadingSynchronizationActive;
        private readonly CharacterCosmeticsScope characterScope = new CharacterCosmeticsScope();
        private GameSave installedSave;
        private Item installedPlayerData;
        private WorldGameObject playerBeforeInstall;
        private ulong defaultAccount;
        private ulong defaultLobby;
        private CharacterHandleContinuation defaultAdmission;
        private bool defaultContextInitialized;

        private const float LoadingSynchronizationRetrySeconds = 1f;

        public PlayerCosmetics LocalCosmetics
        {
            get
            {
                RefreshLocalContext();
                return (_localCosmetics ?? PlayerCosmetics.Default).Clone();
            }
        }

        protected override string LogPrefix => "[CosmeticsSync]";

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnCosmeticsReceived -= OnCosmeticsReceived;
                SteamP2PManager.Instance.OnCosmeticsReceived += OnCosmeticsReceived;
                SteamP2PManager.Instance.OnCosmeticsRequested -= OnCosmeticsRequested;
                SteamP2PManager.Instance.OnCosmeticsRequested += OnCosmeticsRequested;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnCosmeticsReceived -= OnCosmeticsReceived;
                SteamP2PManager.Instance.OnCosmeticsRequested -= OnCosmeticsRequested;
            }
        }

        protected override void OnAwake()
        {
            LoadLocalCosmetics();
        }

        private void LoadLocalCosmetics()
        {
            _localCosmetics = ReadLocalDefaultCosmetics();
            CaptureDefaultContext();
            LoadRecentColors();
            LoadSavedPresets();
        }

        // Reading the machine default must not migrate presets or write config.
        private static PlayerCosmetics ReadLocalDefaultCosmetics()
        {
            PlayerCosmetics cosmetics;
            var config = ModConfig.Instance;
            if (config != null)
            {
                cosmetics = new PlayerCosmetics
                {
                    PantsColor = config.PlayerPantsColor.Value,
                    ShirtColor = config.PlayerShirtColor.Value,
                    HairColor = config.PlayerHairColor.Value,
                    SkinTone = config.PlayerSkinTone.Value,
                    EyeColor = config.PlayerEyeColor.Value,
                    PantsTone = config.PlayerPantsTone.Value,
                    ShirtTone = config.PlayerShirtTone.Value,
                    HairTone = config.PlayerHairTone.Value,
                    SkinShade = config.PlayerSkinShade.Value,
                    EyeTone = config.PlayerEyeTone.Value,
                };
            }
            else
            {
                if (SteamManager.Initialized)
                {
                    ulong steamId = SteamUser.GetSteamID().m_SteamID;
                    cosmetics = PlayerCosmetics.FromSteamID(steamId);
                }
                else
                {
                    cosmetics = PlayerCosmetics.Default;
                }
            }

            return (cosmetics ?? PlayerCosmetics.Default).Clamped();
        }

        public void SetLocalCosmetics(PlayerCosmetics cosmetics)
        {
            if (!TryBeginLocalCosmeticsEdit(out ulong token))
                return;
            if (MainGame.game_started && !PreviewLocalCosmetics(cosmetics, token))
                return;
            CommitPreviewedLocalCosmetics(cosmetics, token);
        }

        /// <summary>
        /// Persists and broadcasts a wardrobe preview that was successfully applied
        /// immediately before this call, without forcing the same atlas work twice.
        /// </summary>
        internal bool CommitPreviewedLocalCosmetics(PlayerCosmetics cosmetics, ulong token)
        {
            if (!TrySnapshot(cosmetics, out CharacterCosmeticsState state) ||
                !IsCurrentLocalCosmeticsEdit(token) ||
                !characterScope.TryCommit(token, state, ValidateInstalledContinuation))
                return false;
            bool scoped = characterScope.HasScope;
            _localCosmetics = ToPlayerCosmetics(state);

            var config = ModConfig.Instance;
            if (!scoped && config != null)
            {
                config.PlayerPantsColor.Value = _localCosmetics.PantsColor;
                config.PlayerShirtColor.Value = _localCosmetics.ShirtColor;
                config.PlayerHairColor.Value = _localCosmetics.HairColor;
                config.PlayerSkinTone.Value = _localCosmetics.SkinTone;
                config.PlayerEyeColor.Value = _localCosmetics.EyeColor;
                config.PlayerPantsTone.Value = _localCosmetics.PantsTone;
                config.PlayerShirtTone.Value = _localCosmetics.ShirtTone;
                config.PlayerHairTone.Value = _localCosmetics.HairTone;
                config.PlayerSkinShade.Value = _localCosmetics.SkinShade;
                config.PlayerEyeTone.Value = _localCosmetics.EyeTone;
            }

            RememberColors(_localCosmetics, true);

            BroadcastLocalCosmetics();
            CoopMod.Logger.LogInfo($"{LogPrefix} Set local cosmetics: {_localCosmetics}");
            return true;
        }

        internal bool TryBeginLocalCosmeticsEdit(out ulong token)
        {
            RefreshLocalContext();
            // A new lobby editor may explicitly edit the machine default after
            // a cancelled load. This does not revive any previous editor token
            // or permit a default to be applied to an active joiner character.
            if (!characterScope.HasScope && characterScope.IsBlocked &&
                !MainGame.game_started && SteamLobbyManager.Instance?.IsInLobby == true)
                characterScope.UseLocalDefault();
            return characterScope.TryBeginEdit(ValidateInstalledContinuation, out token);
        }

        internal bool IsCurrentLocalCosmeticsEdit(ulong token)
        {
            RefreshLocalContext();
            return characterScope.IsCurrentEdit(token, ValidateInstalledContinuation);
        }

        internal bool TryCaptureLocalCharacterCosmetics(
            SteamIdCharacterHandle handle, out CharacterCosmeticsState state, out string error)
        {
            state = null;
            error = null;
            if (!IsCurrentLocalHandle(handle))
            {
                error = "Appearance capture requires the current admitted local character.";
                return false;
            }
            if (!characterScope.TryGetState(ValidateInstalledContinuation, out state))
            {
                if (!characterScope.HasScope && characterScope.IsBlocked)
                    ClearInstalledCharacterCosmetics();
                error = "The committed appearance is not bound to the current character admission.";
                return false;
            }
            return true;
        }

        // Only verified fresh enrollment / legacy migration may seed a profile
        // from this account's local default. Live capture never falls back here.
        internal bool TryCaptureLocalDefaultCosmetics(
            SteamIdCharacterHandle handle, out CharacterCosmeticsState state, out string error)
        {
            return TryCaptureLocalDefaultCosmetics(handle, null, out state, out error);
        }

        internal bool TryCaptureLocalDefaultCosmetics(
            SteamIdCharacterHandle handle, Func<bool> isCurrent,
            out CharacterCosmeticsState state, out string error)
        {
            state = null;
            error = null;
            bool Current() => isCurrent == null || isCurrent();
            if (!Current() || !IsCurrentLocalHandle(handle) || !Current())
            {
                error = "The local appearance seed requires the current admitted character.";
                return false;
            }
            ClearInstalledCharacterCosmetics();
            if (!Current())
            {
                error = "The local appearance seed changed while clearing its prior scope.";
                return false;
            }
            if (!characterScope.UseLocalDefault() || !TrySnapshot(_localCosmetics, out state))
            {
                error = "The local appearance default could not be captured.";
                return false;
            }
            ulong capturedGeneration = characterScope.Generation;
            CaptureDefaultContext();
            if (!Current() || capturedGeneration != characterScope.Generation)
            {
                state = null;
                error = "The local appearance seed changed during default capture.";
                return false;
            }
            return true;
        }

        internal void ClearInstalledCharacterCosmetics()
        {
            characterScope.Invalidate();
            installedSave = null;
            installedPlayerData = null;
            playerBeforeInstall = null;
            _localDriver = null;
            _localCosmetics = ReadLocalDefaultCosmetics();
            CaptureDefaultContext();
        }

        // Only the independently verified host/offline pre-spawn branch may
        // restore default mode without opening a new editor. Late joiner load
        // cleanup can otherwise leave this mode blocked after co-op teardown.
        internal bool RestoreLocalDefaultForTrustedLoad()
        {
            ClearInstalledCharacterCosmetics();
            return characterScope.UseLocalDefault();
        }

        private static bool IsCurrentLocalHandle(SteamIdCharacterHandle handle)
        {
            return handle != null && SteamIdCharacterResolver.TryResolveLocal(
                out SteamIdCharacterHandle current, out CharacterHandleFailure failure) &&
                object.ReferenceEquals(handle, current);
        }

        private bool ValidateInstalledContinuation(CharacterHandleContinuation continuation)
        {
            var save = installedSave;
            var player = installedPlayerData;
            return save != null && object.ReferenceEquals(save, MainGame.me?.save) &&
                SteamIdCharacterResolver.TryResume(continuation, out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure failure) && IsCurrentLocalHandle(handle) &&
                ReferenceEquals(save, installedSave) && ReferenceEquals(save, MainGame.me?.save) &&
                ReferenceEquals(player, installedPlayerData) &&
                SteamIdCharacterResolver.TryResume(continuation, out var current, out _) && ReferenceEquals(current, handle) &&
                CharacterCosmeticsState.EnsureCoverage();
        }

        private static bool SameAdmission(CharacterHandleContinuation first,
            CharacterHandleContinuation second)
        {
            return object.ReferenceEquals(first, second) || first != null && second != null &&
                first.SteamId == second.SteamId && first.RegistryId == second.RegistryId &&
                first.SessionGeneration == second.SessionGeneration &&
                first.AdmissionGeneration == second.AdmissionGeneration;
        }

        private static void ReadDefaultContext(out ulong account, out ulong lobby,
            out CharacterHandleContinuation admission)
        {
            account = SteamManager.Initialized ? SteamUser.GetSteamID().m_SteamID : 0UL;
            lobby = SteamLobbyManager.Instance?.CurrentLobbyID.m_SteamID ?? 0UL;
            admission = null;
            if (SteamIdCharacterResolver.TryResolveLocal(out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure failure))
                SteamIdCharacterResolver.TryCapture(handle, out admission, out failure);
        }

        private void CaptureDefaultContext()
        {
            ReadDefaultContext(out defaultAccount, out defaultLobby, out defaultAdmission);
            defaultContextInitialized = true;
        }

        private void RefreshLocalContext()
        {
            if (characterScope.HasScope)
            {
                if (!characterScope.TryGetState(ValidateInstalledContinuation,
                        out CharacterCosmeticsState ignored) &&
                    !characterScope.HasScope && characterScope.IsBlocked)
                    ClearInstalledCharacterCosmetics();
                return;
            }
            ReadDefaultContext(out ulong account, out ulong lobby,
                out CharacterHandleContinuation admission);
            if (!defaultContextInitialized || account != defaultAccount || lobby != defaultLobby ||
                !SameAdmission(admission, defaultAdmission))
            {
                bool wasBlocked = characterScope.IsBlocked;
                ClearInstalledCharacterCosmetics();
                if (!wasBlocked)
                    characterScope.UseLocalDefault();
            }
        }

        private static bool TrySnapshot(PlayerCosmetics cosmetics, out CharacterCosmeticsState state)
        {
            state = null;
            return cosmetics != null && CharacterCosmeticsState.TryCreate(new[]
            {
                cosmetics.PantsColor, cosmetics.ShirtColor, cosmetics.HairColor,
                cosmetics.SkinTone, cosmetics.EyeColor, cosmetics.PantsTone,
                cosmetics.ShirtTone, cosmetics.HairTone, cosmetics.SkinShade, cosmetics.EyeTone
            }, out state);
        }

        public int[] GetRecentColors(CosmeticCategory category)
        {
            List<int> values = recentColors[(int)category];
            return values.ToArray();
        }

        public PlayerCosmetics[] GetSavedPresetSlots()
        {
            PlayerCosmetics[] result = new PlayerCosmetics[SavedPresetSlotCount];
            for (int index = 0; index < savedPresetSlots.Length; index++)
                result[index] = savedPresetSlots[index]?.Clone();
            return result;
        }

        public bool SaveSavedPresetSlot(int slotIndex, PlayerCosmetics cosmetics)
        {
            if (slotIndex < 0 || slotIndex >= savedPresetSlots.Length || cosmetics == null)
                return false;

            savedPresetSlots[slotIndex] = cosmetics.Clamped();
            PersistSavedPresets();
            return true;
        }

        public bool DeleteSavedPresetSlot(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= savedPresetSlots.Length ||
                savedPresetSlots[slotIndex] == null)
                return false;

            savedPresetSlots[slotIndex] = null;
            PersistSavedPresets();
            return true;
        }

        private void LoadRecentColors()
        {
            foreach (List<int> values in recentColors)
                values.Clear();

            string encoded = ModConfig.Instance?.PlayerRecentCosmeticColors?.Value;
            if (!string.IsNullOrEmpty(encoded))
            {
                bool combinedSelections = encoded.StartsWith("v2:", StringComparison.Ordinal);
                if (combinedSelections)
                    encoded = encoded.Substring(3);
                string[] categories = encoded.Split('|');
                for (int categoryIndex = 0;
                     categoryIndex < recentColors.Length && categoryIndex < categories.Length;
                     categoryIndex++)
                {
                    CosmeticCategory category = (CosmeticCategory)categoryIndex;
                    string[] entries = categories[categoryIndex].Split(',');
                    foreach (string entry in entries)
                    {
                        if (!int.TryParse(entry, out int value))
                            continue;
                        if (!combinedSelections)
                        {
                            if (value < 0 || value >= PlayerCosmetics.GetOptionCount(category))
                                continue;
                            value = PlayerCosmetics.EncodeSelection(
                                value,
                                PlayerCosmetics.DEFAULT_TONE);
                        }
                        if (value < 0 ||
                            value >= PlayerCosmetics.GetSelectionCount(category) ||
                            recentColors[categoryIndex].Contains(value))
                        {
                            continue;
                        }

                        recentColors[categoryIndex].Add(value);
                    }
                }
            }

            RememberColors(_localCosmetics, false);
        }

        private void RememberColors(PlayerCosmetics cosmetics, bool persist)
        {
            if (cosmetics == null)
                return;

            for (int categoryIndex = 0; categoryIndex < recentColors.Length; categoryIndex++)
            {
                CosmeticCategory category = (CosmeticCategory)categoryIndex;
                int value = cosmetics.GetSelection(category);
                List<int> values = recentColors[categoryIndex];
                values.Remove(value);
                values.Insert(0, value);
                if (values.Count > 8)
                    values.RemoveRange(8, values.Count - 8);
            }

            if (!persist || ModConfig.Instance?.PlayerRecentCosmeticColors == null)
                return;

            string[] categories = new string[recentColors.Length];
            for (int categoryIndex = 0; categoryIndex < recentColors.Length; categoryIndex++)
                categories[categoryIndex] = string.Join(",", recentColors[categoryIndex]);
            ModConfig.Instance.PlayerRecentCosmeticColors.Value =
                "v2:" + string.Join("|", categories);
        }

        private void LoadSavedPresets()
        {
            Array.Clear(savedPresetSlots, 0, savedPresetSlots.Length);
            string encoded = ModConfig.Instance?.PlayerCosmeticPresets?.Value;
            if (string.IsNullOrEmpty(encoded))
                return;

            bool fixedSlots = encoded.StartsWith("v2:", StringComparison.Ordinal);
            bool legacySlots = encoded.StartsWith("v1:", StringComparison.Ordinal);
            if (fixedSlots || legacySlots)
                encoded = encoded.Substring(3);

            int nextLegacySlot = 0;
            string[] entries = encoded.Split(';');
            for (int entryIndex = 0; entryIndex < entries.Length; entryIndex++)
            {
                string entry = entries[entryIndex];
                if (string.IsNullOrEmpty(entry))
                    continue;
                try
                {
                    byte[] data = Convert.FromBase64String(entry);
                    if (data.Length < 10)
                        continue;
                    PlayerCosmetics preset = PlayerCosmetics.FromBytes(data).Clamped();
                    int slotIndex = fixedSlots ? entryIndex : nextLegacySlot++;
                    if (slotIndex >= savedPresetSlots.Length)
                        break;
                    savedPresetSlots[slotIndex] = preset;
                }
                catch (FormatException)
                {
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Ignored an invalid saved cosmetic preset");
                }
            }
            if (!fixedSlots)
                PersistSavedPresets();
        }

        private void PersistSavedPresets()
        {
            if (ModConfig.Instance?.PlayerCosmeticPresets == null)
                return;
            string[] entries = new string[savedPresetSlots.Length];
            for (int index = 0; index < savedPresetSlots.Length; index++)
            {
                entries[index] = savedPresetSlots[index] == null
                    ? string.Empty
                    : Convert.ToBase64String(savedPresetSlots[index].ToBytes());
            }
            ModConfig.Instance.PlayerCosmeticPresets.Value =
                "v2:" + string.Join(";", entries);
        }

        /// <summary>
        /// Applies an uncommitted wardrobe selection to this machine only. It does
        /// not write config or notify peers; SetLocalCosmetics is the commit path.
        /// </summary>
        internal bool PreviewLocalCosmetics(PlayerCosmetics cosmetics, ulong token)
        {
            if (!IsCurrentLocalCosmeticsEdit(token) ||
                !TrySnapshot(cosmetics, out CharacterCosmeticsState state))
                return false;
            EnsureLocalPlayerDriver();
            if (_localDriver == null)
                return false;

            PlayerCosmeticsDriver driver = _localDriver;
            driver.SetCosmetics(ToPlayerCosmetics(state));
            return driver.LastApplySucceeded && IsCurrentLocalCosmeticsEdit(token);
        }

        public void EnsureLocalPlayerDriver()
        {
            RefreshLocalContext();
            if (!TryGetPresentationPlayer(out WorldGameObject player))
            {
                _localDriver = null;
                return;
            }

            if (_localDriver != null && _localDriver.gameObject == player.gameObject)
                return;

            _localDriver = player.GetComponent<PlayerCosmeticsDriver>();
            if (_localDriver == null)
                _localDriver = player.gameObject.AddComponent<PlayerCosmeticsDriver>();

            _localDriver.SetCosmetics(_localCosmetics ?? PlayerCosmetics.Default);
            CoopMod.Logger.LogInfo($"{LogPrefix} Bound cosmetics driver to the local player");
        }

        private bool TryGetPresentationPlayer(out WorldGameObject player, bool requireGameStarted = true)
        {
            player = null;
            if (characterScope.IsBlocked || requireGameStarted && !MainGame.game_started)
                return false;
            if (characterScope.HasScope)
            {
                if (!characterScope.TryGetState(ValidateInstalledContinuation,
                        out CharacterCosmeticsState ignored) ||
                    !SteamIdCharacterResolver.TryResume(characterScope.Continuation,
                        out SteamIdCharacterHandle handle, out CharacterHandleFailure failure) ||
                    !SteamIdCharacterResolver.TryResolveLocalWorldObject(handle, out player, out failure) ||
                    object.ReferenceEquals(player, playerBeforeInstall) ||
                    !object.ReferenceEquals(player.data, installedPlayerData))
                {
                    player = null;
                    return false;
                }
            }
            else
            {
                // Host/offline keep the machine default. An online joiner must
                // have a verified character install, never a downloaded host look.
                if (IsOnline && !IsHost)
                    return false;
                player = MainGame.me?.player;
            }
            return player != null && player.gameObject != null;
        }

        private bool TryGetBroadcastState(out CharacterCosmeticsState state)
        {
            state = null;
            RefreshLocalContext();
            if (characterScope.IsBlocked || !IsOnline)
                return false;
            if (characterScope.HasScope)
                // Loading waits for this exchange before game_started is final.
                // The new actor / prepared Item identity is sufficient here;
                // renderer binding continues to wait for normal game readiness.
                return TryGetPresentationPlayer(out WorldGameObject ignored, false) &&
                    characterScope.TryGetState(ValidateInstalledContinuation, out state);
            return IsHost && TrySnapshot(_localCosmetics, out state);
        }

        private void Update()
        {
            if (Time.unscaledTime >= _nextLocalDriverCheck)
            {
                _nextLocalDriverCheck = Time.unscaledTime + 0.5f;
                EnsureLocalPlayerDriver();
            }

            if (loadingSynchronizationActive &&
                Time.unscaledTime >= nextLoadingSynchronizationRetryAt)
            {
                SynchronizeLoadingCosmetics();
            }
        }

        /// <summary>
        /// Starts the loading-screen appearance exchange. Saved preset slots stay local;
        /// only the active appearance is exchanged and tracked here.
        /// </summary>
        public void BeginLoadingSynchronization()
        {
            loadingExpectedPeers.Clear();
            ClearRemoteAppearanceReceipts();
            loadingSynchronizationActive = true;
            nextLoadingSynchronizationRetryAt = 0f;
            RefreshLoadingExpectedPeers();
            SynchronizeLoadingCosmetics();

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Loading synchronization started for " +
                $"{loadingExpectedPeers.Count} remote keeper(s)");
        }

        public bool IsLoadingSynchronizationReady(
            int expectedRemotePlayers,
            out int receivedCount)
        {
            expectedRemotePlayers = Math.Max(0, expectedRemotePlayers);
            RefreshLoadingExpectedPeers();

            receivedCount = 0;
            foreach (ulong peerID in loadingExpectedPeers)
            {
                if (HasCurrentRemoteCosmetics(new CSteamID(peerID)))
                    receivedCount++;
            }

            if (expectedRemotePlayers == 0)
                return true;

            return loadingExpectedPeers.Count >= expectedRemotePlayers &&
                   receivedCount >= expectedRemotePlayers;
        }

        public bool IsLoadingSynchronizationReady(
            IEnumerable<CSteamID> requiredRemotePlayers,
            out int receivedCount)
        {
            RefreshLoadingExpectedPeers();
            receivedCount = 0;
            if (requiredRemotePlayers == null)
                return false;

            var required = new HashSet<ulong>();
            foreach (CSteamID peer in requiredRemotePlayers)
            {
                if (peer == CSteamID.Nil || peer == SteamUser.GetSteamID() ||
                    !required.Add(peer.m_SteamID))
                    return false;
                if (HasCurrentRemoteCosmetics(peer))
                    receivedCount++;
            }
            return receivedCount == required.Count;
        }

        public void CompleteLoadingSynchronization()
        {
            loadingSynchronizationActive = false;
            nextLoadingSynchronizationRetryAt = 0f;
            loadingExpectedPeers.Clear();
        }

        private void SynchronizeLoadingCosmetics()
        {
            nextLoadingSynchronizationRetryAt =
                Time.unscaledTime + LoadingSynchronizationRetrySeconds;
            RefreshLoadingExpectedPeers();

            BroadcastLocalCosmetics();
            foreach (ulong peerID in loadingExpectedPeers)
            {
                if (!remoteCosmeticsByPeer.ContainsKey(peerID))
                    RequestCosmeticsFrom(new CSteamID(peerID));
            }
        }

        private void RefreshLoadingExpectedPeers()
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (!SteamManager.Initialized || lobby == null || !lobby.IsInLobby ||
                lobby.CurrentLobbyID == CSteamID.Nil)
            {
                return;
            }

            CSteamID localID = SteamUser.GetSteamID();
            int memberCount = lobby.GetLobbyMemberCount();
            for (int index = 0; index < memberCount; index++)
            {
                CSteamID memberID = SteamMatchmaking.GetLobbyMemberByIndex(
                    lobby.CurrentLobbyID,
                    index);
                if (memberID != CSteamID.Nil && memberID != localID)
                    loadingExpectedPeers.Add(memberID.m_SteamID);
            }
        }

        public void BroadcastLocalCosmetics()
        {
            var manager = SteamP2PManager.Instance;
            ulong generation = characterScope.Generation;
            var local = _localCosmetics;
            if (TryGetBroadcastState(out CharacterCosmeticsState state))
                manager?.BroadcastCosmetics(state.ToBytes(), () =>
                    ReferenceEquals(manager, SteamP2PManager.Instance) && generation == characterScope.Generation &&
                    ReferenceEquals(local, _localCosmetics) && CharacterCosmeticsState.EnsureCoverage());
        }

        public void SendCosmeticsTo(CSteamID targetID)
        {
            var manager = SteamP2PManager.Instance;
            ulong generation = characterScope.Generation;
            var local = _localCosmetics;
            if (TryGetBroadcastState(out CharacterCosmeticsState state))
                manager?.SendCosmetics(targetID, state.ToBytes(), () =>
                    ReferenceEquals(manager, SteamP2PManager.Instance) && generation == characterScope.Generation &&
                    ReferenceEquals(local, _localCosmetics) && CharacterCosmeticsState.EnsureCoverage());
        }

        public void RequestCosmeticsFrom(CSteamID targetID)
        {
            SteamP2PManager.Instance?.RequestCosmetics(targetID);
        }

        public void OnCoopStarted()
        {
            CSteamID primaryPeer =
                OnlineCoopManager.Instance?.RemotePlayerSteamID ?? CSteamID.Nil;
            RefreshPrimaryRemoteCosmetics(primaryPeer);

            StartCoroutine(SendCosmeticsAfterDelay(0.5f));
        }

        private System.Collections.IEnumerator SendCosmeticsAfterDelay(float delay)
        {
            yield return new WaitForSeconds(delay);
            BroadcastLocalCosmetics();
        }

        public void OnCoopEnded()
        {
            ClearInstalledCharacterCosmetics();
            characterScope.UseLocalDefault();
            CompleteLoadingSynchronization();
            ClearRemoteAppearanceReceipts();
            _remoteDriver = null;
            remoteDriversByPeer.Clear();
        }

        private void OnCosmeticsRequested(CSteamID senderID)
        {
            string senderName = SteamFriends.GetFriendPersonaName(senderID);
            CoopMod.Logger.LogInfo($"{LogPrefix} Cosmetics requested by {senderName}");

            SendCosmeticsTo(senderID);
        }

        public void CyclePantsColor(int direction = 1)
        {
            PlayerCosmetics cosmetics = LocalCosmetics;
            cosmetics.PantsColor =
                (cosmetics.PantsColor + direction + PlayerCosmetics.MAX_PANTS_OPTIONS) %
                PlayerCosmetics.MAX_PANTS_OPTIONS;
            SetLocalCosmetics(cosmetics);
        }

        public void CycleShirtColor(int direction = 1)
        {
            PlayerCosmetics cosmetics = LocalCosmetics;
            cosmetics.ShirtColor =
                (cosmetics.ShirtColor + direction + PlayerCosmetics.MAX_SHIRT_OPTIONS) %
                PlayerCosmetics.MAX_SHIRT_OPTIONS;
            SetLocalCosmetics(cosmetics);
        }

        public void CycleHairColor(int direction = 1)
        {
            PlayerCosmetics cosmetics = LocalCosmetics;
            cosmetics.HairColor =
                (cosmetics.HairColor + direction + PlayerCosmetics.MAX_HAIR_OPTIONS) %
                PlayerCosmetics.MAX_HAIR_OPTIONS;
            SetLocalCosmetics(cosmetics);
        }

        public void RandomizeCosmetics()
        {
            SetLocalCosmetics(PlayerCosmetics.Random());
        }
    }
}
