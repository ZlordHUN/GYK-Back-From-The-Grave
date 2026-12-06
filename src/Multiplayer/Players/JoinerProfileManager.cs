using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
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
    /// <summary>
    /// Persists the joiner's personal inventory, loadout, money, carried item,
    /// health, energy state, player progress/durability, maximum stats,
    /// technology-point and refugee-gratitude balances, active effects, appearance, and
    /// personal story-grant receipts across host-save loads.
    /// The transferred host save remains authoritative for quests, technology, NPCs,
    /// world flags, and every other shared campaign field.
    /// </summary>
    public partial class JoinerProfileManager : MonoBehaviour
    {


        /// <summary>
        /// Host-assigned or profile-stored campaign identification colour for the
        /// active Steam-ID character. Null means the character has no assignment
        /// yet; a missing value is never replaced with a guessed default.
        /// </summary>


        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            DontDestroyOnLoad(gameObject);
            CoopMod.Logger.LogInfo(
                "[JoinerProfile] Initialized " +
                "(personal inventory/loadout/money/carried item/health/energy/progress/durability/maximum stats/technology points/refugee gratitude/effects/parameters/story receipts)");
            // Refuse the character boundary up front when the record or the
            // GameRes bag has a field the manifest does not classify. The
            // verdict is cached, so the capture, codec and install paths pay it
            // once.
            EnsureRecordManifestCoverage();
        }


        /// <summary>
        /// Selects or creates the Steam-ID character before the vanilla load
        /// transition begins. A missing record for an existing enrollment is not
        /// interpreted as a new player and never falls back to the host character.
        /// </summary>
        public bool TryPrepareHostSaveLoadAsJoiner(
            string hostSlot,
            string saveHash,
            int worldSeed,
            out string error)
        {
            return TryPrepareHostSaveLoadAsJoiner(
                hostSlot, saveHash, worldSeed, out error, out _);
        }

        public bool TryPrepareHostSaveLoadAsJoiner(
            string hostSlot,
            string saveHash,
            int worldSeed,
            out string error,
            out CharacterHandleContinuation preparation)
        {
            return TryPrepareHostSaveLoadAsJoiner(
                hostSlot, saveHash, worldSeed, out error, out preparation, out _);
        }

        internal bool TryPrepareHostSaveLoadAsJoiner(
            string hostSlot,
            string saveHash,
            int worldSeed,
            out string error,
            out CharacterHandleContinuation preparation,
            out object preparationAttempt)
        {
            error = string.Empty;
            preparation = null;
            preparationAttempt = null;
            if (!IsEnabled())
            {
                error = "Personal character persistence is disabled.";
                return false;
            }

            // Identity and live-player resolution call external account code.
            // Do not let an older invocation adopt (or stop) a replacement load
            // prepared synchronously by one of those reads.
            object entryAttempt = preparedCharacterLoadAttempt;
            CharacterHandleContinuation entryContinuation = pendingCharacterContinuation;
            ulong entrySession = SteamIdCharacterResolver.SessionGeneration;
            bool entrySessionActive = SteamIdCharacterResolver.IsSessionActive;
            MainGame entryGame = MainGame.me;
            GameSave entrySave = entryGame?.save;
            WorldGameObject entryPlayer = entryGame?.player;
            Item entryItem = entryPlayer?.data;
            GameRes entryParameters = entryItem?.GetParams();
            SteamLobbyManager entryLobby = SteamLobbyManager.Instance;
            ulong entryLobbyId = entryLobby?.CurrentLobbyID.m_SteamID ?? 0;
            bool entryInLobby = entryLobby?.IsInLobby == true;
            bool entryRejected = rejectedPreparedLoad;
            string entryHash = activeSaveHash;
            bool EntryCurrent() => ReferenceEquals(Instance, this) &&
                ReferenceEquals(entryAttempt, preparedCharacterLoadAttempt) &&
                ReferenceEquals(entryContinuation, pendingCharacterContinuation) &&
                entrySession == SteamIdCharacterResolver.SessionGeneration &&
                entrySessionActive == SteamIdCharacterResolver.IsSessionActive &&
                ReferenceEquals(entryGame, MainGame.me) && ReferenceEquals(entrySave, entryGame?.save) &&
                ReferenceEquals(entryPlayer, entryGame?.player) &&
                ReferenceEquals(entryItem, entryPlayer?.data) &&
                ReferenceEquals(entryParameters, entryItem?.GetParams()) &&
                ReferenceEquals(entryLobby, SteamLobbyManager.Instance) &&
                entryLobbyId == (entryLobby?.CurrentLobbyID.m_SteamID ?? 0) &&
                entryInLobby == (entryLobby?.IsInLobby == true) &&
                entryRejected == rejectedPreparedLoad && entryHash == activeSaveHash;

            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle characterHandle,
                    out CharacterHandleFailure handleFailure))
            {
                CoopMod.Logger.LogError(
                    "[JoinerProfile] Refusing character preparation without " +
                    $"the local Steam-ID handle ({handleFailure})");
                error = "The local character identity is unavailable.";
                return false;
            }
            if (!EntryCurrent())
            {
                error = "Character preparation was replaced during identity resolution.";
                return false;
            }
            if (!SteamIdCharacterResolver.TryCapture(
                    characterHandle,
                    out CharacterHandleContinuation characterContinuation,
                    out CharacterHandleFailure continuationFailure))
            {
                CoopMod.Logger.LogError(
                    "[JoinerProfile] Refusing character preparation without " +
                    $"a current local binding ({continuationFailure})");
                error = "The local character identity is unavailable.";
                return false;
            }

            WorldGameObject playerBeforeLoad = null;
            SteamIdCharacterResolver.TryResolveLocalWorldObject(
                characterHandle,
                out playerBeforeLoad,
                out CharacterHandleFailure _);
            if (!EntryCurrent())
            {
                error = "Character preparation was replaced during player resolution.";
                return false;
            }
            if (!TryNormalizeSaveIdentity(
                    hostSlot,
                    saveHash,
                    out string normalizedSlot,
                    out string normalizedHash) ||
                worldSeed < 0)
            {
                CoopMod.Logger.LogError(
                    $"[JoinerProfile] Refusing host-save load without a valid save " +
                    $"revision (slot='{hostSlot ?? string.Empty}', " +
                    $"hashLength={saveHash?.Length ?? 0}, world={worldSeed})");
                error = "The host save has no valid campaign revision identity.";
                return false;
            }

            if (!TryStopPreviousCharacterRestore(out error))
                return false;
            if (!EntryCurrent())
            {
                error = "Character preparation was replaced while stopping its previous restore.";
                return false;
            }

            activeSaveHash = normalizedHash;
            activeWorldSeed = worldSeed;
            appliedThisSession = false;
            rejectedPreparedLoad = false;
            pendingLoadProfile = null;
            // A previous campaign's assignment must not leak into this one.
            storedIdentificationColor = null;
            pendingCharacterHandle = characterHandle;
            BeginPreparedCharacterLoadAttempt();
            preparationAttempt = preparedCharacterLoadAttempt;
            pendingCharacterContinuation = characterContinuation;
            pendingProfileInstalledBeforeSpawn = false;
            nativeNewGameCharacterArmed = false;

            var preparationScope = new ProfileCommitScope(this, requireLivePlayer: false);
            bool PreparationCurrent() => preparationScope.IsCurrent();

            try
            {
                if (!preparationScope.TryBindHost(CSteamID.Nil, requireSender: false) ||
                    !EnsureRecordManifestCoverage() || !PreparationCurrent())
                {
                    error = "The character preparation lost its host/session authority or field coverage.";
                    return false;
                }
                string path = ResolveProfilePath(
                    normalizedSlot,
                    normalizedHash,
                    worldSeed,
                    characterHandle,
                    PreparationCurrent);
                string prefix = ResolveProfilePrefix(
                    worldSeed,
                    characterHandle,
                    PreparationCurrent);
                if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(prefix))
                {
                    error = "The local character identity is unavailable.";
                    return false;
                }

                bool exactRecordExists =
                    File.Exists(path) || File.Exists(path + ".backup");
                JoinerProfile profile = JoinerProfile.LoadResilient(path);
                if (!PreparationCurrent())
                {
                    error = "The character preparation was replaced while reading its record.";
                    return false;
                }
                if (profile != null && !profile.IsBoundToRevision(normalizedHash))
                {
                    PreserveUnboundProfile(path);
                    error =
                        "The saved character belongs to a different campaign revision.";
                    return false;
                }

                // A record whose own identity claim names another character is
                // never installed as this one. The file name is Steam-ID scoped,
                // so this is the check that survives a copied, renamed or
                // restored-by-hand file: the bytes have to agree with the path.
                if (profile != null && !profile.IsBoundToCharacter(characterHandle))
                {
                    PreserveForeignCharacterProfile(path);
                    error =
                        "The saved character record belongs to a different " +
                        "Steam-ID character.";
                    return false;
                }

                if (profile != null &&
                    !TryValidateSourceCapsuleForCurrentPreparation(
                        profile, characterHandle, PreparationCurrent, out error))
                    return false;

                if (profile == null && exactRecordExists)
                {
                    error =
                        "The saved character record is corrupt; entry was stopped " +
                        "instead of copying the host character.";
                    return false;
                }

                bool admittedReturningProfile = false;
                if (profile == null && HasEnrollmentEvidence(prefix))
                {
                    bool returningAdmitted = false;
                    JoinerProfile returningProfile = null;
                    string returningRefusal = string.Empty;
                    TryAdmitReturningCharacterAtLocalReplica(prefix, normalizedHash,
                        characterHandle, characterContinuation, preparationScope,
                        PreparationCurrent, ref returningAdmitted, ref returningProfile,
                        ref returningRefusal);
                    if (!PreparationCurrent())
                    {
                        ClearVerifiedCampaignHeadForPreparation(
                            preparationAttempt, characterContinuation);
                        error =
                            "The character preparation changed during return admission.";
                        return false;
                    }
                    if (!returningAdmitted || returningProfile == null)
                    {
                        CharacterRecordLineage recorded =
                            ResolveRecordedLineage(prefix);
                        string recordedText = recorded == null
                            ? "none"
                            : "campaign=" + recorded.Head.CampaignIdText +
                              ",revision=" + recorded.Head.Revision;
                        error =
                            "This character is enrolled in the campaign, but no " +
                            "verified record exists for the selected revision. " +
                            "Recorded=" + recordedText + ". " +
                            "Carry-forward requires a retained head chain that " +
                            "proves the recorded revision is an ancestor of the " +
                            "current one; the host has not published one." +
                            (string.IsNullOrEmpty(returningRefusal)
                                ? string.Empty
                                : " Return admission: " + returningRefusal + ".");
                        return false;
                    }
                    profile = returningProfile;
                    admittedReturningProfile = true;
                }

                if (profile == null)
                {
                    if (!TryEnrollFreshCharacter(characterHandle, path, prefix,
                            normalizedHash, PreparationCurrent, out profile, out error))
                        return false;
                }
                else
                {
                    if (!PreparationCurrent())
                    {
                        ClearVerifiedCampaignHeadForPreparation(
                            preparationAttempt, characterContinuation);
                        error = "The character preparation was replaced before enrollment validation.";
                        return false;
                    }
                    EnsureEnrollmentMarker(prefix);
                }

                if (!PreparationCurrent())
                {
                    ClearVerifiedCampaignHeadForPreparation(
                        preparationAttempt, characterContinuation);
                    error = "The character preparation was replaced before restoration.";
                    return false;
                }
                activeSourceCapsuleCustody = profile.SourceCapsuleCustody;
                // A profile loaded from disk carries its own recorded claim, but
                // this path supplies no independently verified committed head,
                // so no new claim is bound here. An admitted returning profile
                // already carries the verified head and must keep it through the
                // load so the next commit can write a claim.
                if (!admittedReturningProfile) ClearVerifiedCampaignHead();
                pendingLoadProfile = profile;
                bool started = TryStartPreparedCharacterRestore(playerBeforeLoad,
                    characterContinuation, out error);
                if (!started || !PreparationCurrent())
                {
                    ClearVerifiedCampaignHeadForPreparation(
                        preparationAttempt, characterContinuation);
                    if (started)
                        error = "Character preparation lost its authority or target during restore startup.";
                    // Failed scheduling must not authorize a delayed native
                    // spawn. Do not latch a replacement started by its callback.
                    if (ReferenceEquals(pendingCharacterContinuation, characterContinuation) &&
                        ReferenceEquals(preparedCharacterLoadAttempt, preparationAttempt))
                        rejectedPreparedLoad = true;
                    return false;
                }
                // Return this invocation's captured ownership, never whatever a
                // callback may have installed as the current preparation later.
                preparation = characterContinuation;
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError(
                    $"[JoinerProfile] Character load preparation failed: {ex.Message}");
                error = "The personal character record could not be prepared.";
                if (ReferenceEquals(pendingCharacterContinuation, characterContinuation) &&
                    ReferenceEquals(preparedCharacterLoadAttempt, preparationAttempt))
                {
                    pendingLoadProfile = null;
                    activeSourceCapsuleCustody = null;
                    ClearVerifiedCampaignHead();
                    pendingCharacterHandle = null;
                    pendingCharacterContinuation = null;
                }
                return false;
            }
        }

        private void ClearVerifiedCampaignHeadForPreparation(object preparationAttempt,
            CharacterHandleContinuation characterContinuation)
        {
            if (ReferenceEquals(pendingCharacterContinuation, characterContinuation) &&
                ReferenceEquals(preparedCharacterLoadAttempt, preparationAttempt))
                ClearVerifiedCampaignHead();
        }


        public void OnSynchronizedNewGameStartedAsJoiner()
        {
            OnSynchronizedNewGameStartedAsJoiner(out _);
        }

        public void OnSynchronizedNewGameStartedAsJoiner(
            out CharacterHandleContinuation preparation)
        {
            preparation = null;
            if (!IsEnabled())
                return;

            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle characterHandle,
                    out CharacterHandleFailure handleFailure))
            {
                rejectedPreparedLoad = true;
                CoopMod.Logger.LogError(
                    "[JoinerProfile] Refused synchronized new-game character " +
                    $"activation ({handleFailure})");
                return;
            }
            if (!SteamIdCharacterResolver.TryCapture(
                    characterHandle,
                    out CharacterHandleContinuation characterContinuation,
                    out CharacterHandleFailure continuationFailure))
            {
                rejectedPreparedLoad = true;
                CoopMod.Logger.LogError(
                    "[JoinerProfile] Refused synchronized new-game character " +
                    $"activation ({continuationFailure})");
                return;
            }

            activeSaveHash = string.Empty;
            activeWorldSeed = -1;
            pendingLoadProfile = null;
            pendingCharacterHandle = characterHandle;
            BeginPreparedCharacterLoadAttempt();
            pendingCharacterContinuation = characterContinuation;
            pendingProfileInstalledBeforeSpawn = false;
            nativeNewGameCharacterArmed = true;
            rejectedPreparedLoad = false;
            appliedThisSession = true;
            CoopMod.Logger.LogInfo(
                "[JoinerProfile] Native new-game character is active; its first " +
                "host save commit will establish the campaign-scoped record");
            preparation = characterContinuation;
        }



        /// <summary>
        /// Host: announce the exact save revision after the .dat write completed.
        /// This legacy receipt-time notice is authenticated and bounded, but it is
        /// not an atomic character checkpoint. The coordinated prepare/freeze/ACK
        /// transaction must replace it before profile durability can be certified.
        /// </summary>
        public static void NotifyHostSaveCompleted(SaveSlotData slot)
        {
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            if (!IsEnabled() || coop == null ||
                !coop.IsOnlineCoopEnabled || !coop.IsHost ||
                !MainGame.game_started || slot == null ||
                string.IsNullOrEmpty(slot.filename_no_extension))
            {
                return;
            }

            try
            {
                string saveHash = SaveHashCache.ComputeSlotHash(
                    slot.filename_no_extension);
                if (!TryNormalizeSaveIdentity(
                        slot.filename_no_extension,
                        saveHash,
                        out string normalizedSlot,
                        out string normalizedHash))
                {
                    CoopMod.Logger.LogWarning(
                        $"[JoinerProfile] Host save '{slot.filename_no_extension}' " +
                        "completed but its fingerprint could not be read");
                    return;
                }

                byte[] payload;
                using (var writer = new MsgWriter(Op.JoinerProfileCommit))
                {
                    writer.Write(normalizedSlot);
                    writer.Write(normalizedHash);
                    payload = writer.ToArray();
                }

                SteamP2PManager transport = SteamP2PManager.Instance;
                if (transport == null)
                {
                    CoopMod.Logger.LogError(
                        "[JoinerProfile] Cannot publish host save notice: " +
                        "transport is unavailable");
                    return;
                }

                CSteamID[] peers = transport.GetCurrentAdmittedRemotePeers();
                int accepted = 0;
                int rejected = 0;
                for (int i = 0; i < peers.Length; i++)
                {
                    if (transport.SendBinary(peers[i], payload))
                        accepted++;
                    else
                        rejected++;
                }

                if (rejected > 0)
                {
                    CoopMod.Logger.LogError(
                        $"[JoinerProfile] Host save notice was rejected for " +
                        $"{rejected} admitted peer(s) (slot='{normalizedSlot}', " +
                        $"hash={ShortHash(normalizedHash)}); accepted={accepted}. " +
                        "No newer live state will be rebound to this revision.");
                }
                else
                {
                    CoopMod.Logger.LogInfo(
                        $"[JoinerProfile] Published host save notice to " +
                        $"{accepted} admitted peer(s) (slot='{normalizedSlot}', " +
                        $"hash={ShortHash(normalizedHash)})");
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[JoinerProfile] Failed to publish host save commit: {ex.Message}");
            }
        }





        /// <summary>
        /// Mutation callers report changes through this compatibility hook, but
        /// writing in place would corrupt rollback by changing the snapshot bound
        /// to the currently loaded host revision. The atomic checkpoint coordinator
        /// will replace this no-op and the legacy post-save receipt together.
        /// </summary>
        public static void NotifyPersonalInventoryChanged(string reason)
        {
            // Deliberately no-op. No current callback is an atomic transaction boundary.
        }

        internal static bool IsOwnedByLocalPlayer(Item item)
        {
            return SteamIdCharacterResolver.TryResolveLocal(
                       out SteamIdCharacterHandle handle,
                       out CharacterHandleFailure _) &&
                   IsOwnedByCharacter(handle, item);
        }

        internal static bool IsOwnedByCharacter(
            SteamIdCharacterHandle handle,
            Item item)
        {
            if (item == null ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out WorldGameObject player,
                    out CharacterHandleFailure _))
            {
                return false;
            }

            Item playerData = player.data;
            return playerData != null &&
                   ContainsItemReference(playerData, item, 0);
        }

        private static bool ContainsItemReference(
            Item root,
            Item target,
            int depth)
        {
            if (root == null || target == null || depth > 4)
                return false;
            if (object.ReferenceEquals(root, target))
                return true;

            return ContainsItemReference(
                       root.inventory,
                       target,
                       depth + 1) ||
                   ContainsItemReference(
                       root.secondary_inventory,
                       target,
                       depth + 1);
        }

        private static bool ContainsItemReference(
            List<Item> items,
            Item target,
            int depth)
        {
            if (items == null)
                return false;

            for (int i = 0; i < items.Count; i++)
            {
                if (ContainsItemReference(items[i], target, depth))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Refuses a capture, codec or install of the character record or the
        /// player GameRes bag when reflection finds a field the field manifest
        /// does not classify. The verdict is cached: the types are fixed for the
        /// process, and a mismatch must fail closed once, not per frame.
        /// </summary>



        private static string ResolveProfilePath(
            string hostSlot,
            string saveHash,
            int worldSeed,
            SteamIdCharacterHandle characterHandle,
            Func<bool> isCurrent = null)
        {
            if (!TryNormalizeSaveIdentity(
                    hostSlot,
                    saveHash,
                    out string normalizedSlot,
                    out string normalizedHash))
            {
                return null;
            }

            string prefix = ResolveProfilePrefix(
                worldSeed,
                characterHandle,
                isCurrent);
            if (string.IsNullOrEmpty(prefix))
                return null;

            // The .info payload transferred by the game does not serialize
            // filename_no_extension, so a full download can legitimately have no
            // host slot name here. The SHA-256 is already the exact .dat revision;
            // the prefix additionally scopes it to this player, host, and world.
            string identityHash = SaveHashCache.ComputeHash(
                Encoding.UTF8.GetBytes("revision\n" + normalizedHash));
            return string.IsNullOrEmpty(identityHash)
                ? null
                : $"{prefix}_{identityHash}.bin";
        }

        private static bool HasEnrollmentEvidence(string prefix)
        {
            if (string.IsNullOrEmpty(prefix))
                return false;
            if (File.Exists(prefix + ".enrolled"))
                return true;

            string directory = Path.GetDirectoryName(prefix);
            string name = Path.GetFileName(prefix) + "_";
            if (string.IsNullOrEmpty(directory) ||
                string.IsNullOrEmpty(name) ||
                !Directory.Exists(directory))
            {
                return false;
            }

            foreach (string candidate in Directory.EnumerateFiles(
                directory,
                name + "*",
                SearchOption.TopDirectoryOnly))
            {
                return true;
            }
            return false;
        }

        private static void EnsureEnrollmentMarker(string prefix)
        {
            if (string.IsNullOrEmpty(prefix))
                throw new InvalidOperationException("Enrollment identity is unavailable.");

            string path = prefix + ".enrolled";
            if (File.Exists(path))
                return;

            string temporary = path + ".new";
            if (File.Exists(temporary))
                File.Delete(temporary);
            File.WriteAllText(temporary, "1\n", Encoding.ASCII);
            try
            {
                File.Move(temporary, path);
            }
            catch (IOException)
            {
                if (!File.Exists(path))
                    throw;
                File.Delete(temporary);
            }
        }


        private static void PreserveUnboundProfile(string path)
        {
            if (string.IsNullOrEmpty(path))
                return;

            try
            {
                PreserveFile(path, path + ".pre-v5");
                PreserveFile(path + ".backup", path + ".backup.pre-v5");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[JoinerProfile] Could not preserve legacy profile: {ex.Message}");
            }
        }

        /// <summary>
        /// Moves a record that claims another character out of the way instead of
        /// leaving it at the path this character looks up. The file is copied, not
        /// deleted: it is another character's state and may still be the only copy
        /// of it. Entry is refused either way, so nothing is installed from it.
        /// </summary>
        private static void PreserveForeignCharacterProfile(string path)
        {
            if (string.IsNullOrEmpty(path))
                return;

            try
            {
                PreserveFile(path, path + ".foreign-character");
                PreserveFile(
                    path + ".backup",
                    path + ".backup.foreign-character");
                CoopMod.Logger.LogWarning(
                    "[JoinerProfile] Preserved a character record that claims a " +
                    "different Steam-ID character");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[JoinerProfile] Could not preserve foreign character " +
                    $"profile: {ex.Message}");
            }
        }

        private static void PreserveFile(string source, string destination)
        {
            if (File.Exists(source) && !File.Exists(destination))
                File.Copy(source, destination);
        }



        private sealed partial class JoinerProfile
        {


            public static JoinerProfile CreateFreshCharacter(
                SteamIdCharacterHandle characterHandle, Func<bool> canCapture)
            {
                if (canCapture == null || !canCapture()) return null;
                if (!EnsureRecordManifestCoverage())
                    return null;
                try
                {
                    var save = new GameSave();
                    if (!canCapture()) return null;
                    save.InitPlayersInventory();
                    if (!canCapture()) return null;
                    Item data = save.GetSavedPlayerInventory();
                    if (!canCapture()) return null;
                    // New characters have not already consumed the world's rewards.
                    data.SetParam(StoryCatalogRuntime.LegacyReceiptAdoptionId, 1f);
                    if (!canCapture()) return null;
                    Vector3 position = World.player_default_pos;
                    if (!canCapture()) return null;
                    var profile = new JoinerProfile();
                    return profile.CaptureFromPlayerState(
                            data,
                            save,
                            position,
                            null,
                            characterHandle,
                            useLocalAppearanceDefault: true, canCapture: canCapture,
                            captureCampaignValues: null,
                            expectedOwnerResiduals: null,
                            mixedStatBinding: null)
                        ? profile
                        : null;
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogError(
                        $"[JoinerProfile] Native fresh-character creation failed: " +
                        ex.Message);
                    return null;
                }
            }

            public bool CaptureFromLivePlayer(
                WorldGameObject player,
                SteamIdCharacterHandle characterHandle, Func<bool> isCurrentAttempt)
            {
                return CaptureFromLivePlayer(player, characterHandle, null, null,
                    isCurrentAttempt);
            }

            /// <summary>
            /// Captures a live profile only when the caller carries the exact
            /// current campaign mixed-stat projection and this owner's already
            /// admitted residual record. Raw body_max alone cannot separate
            /// campaign capacity from owner state.
            /// </summary>
            internal bool CaptureFromLivePlayer(
                WorldGameObject player,
                SteamIdCharacterHandle characterHandle,
                CampaignMixedStatValues captureCampaignValues,
                PersonalMixedStatResiduals expectedOwnerResiduals,
                Func<bool> isCurrentAttempt)
            {
                if (!EnsureRecordManifestCoverage())
                    return false;
                Item data = player?.data;
                GameSave save = MainGame.me?.save;
                if (player == null || data == null || save == null)
                    return false;

                // The residual verification runs inside the native capture
                // callbacks below. Bind it first to the accepted session, the
                // enrollment's live head when one is bound, the exact character and
                // its parameter bag; a typed session that cannot authenticate
                // captures nothing. An untyped session keeps the original route.
                MixedStatOperationBinding mixedStatBinding = null;
                if (captureCampaignValues != null && expectedOwnerResiduals != null)
                {
                    if (MixedStatOperationBindings.TryCapture(
                            MixedStatOperationKind.OwnerResidualCapture, 0UL,
                            characterHandle?.SteamId ?? 0UL, data.GetParams(),
                            null, 0UL, null, null, out mixedStatBinding,
                            out string bindingError) == MixedStatBindingStatus.Refused)
                    {
                        CoopMod.Logger.LogWarning(
                            "[JoinerProfile] Refused live mixed-stat capture: " +
                            bindingError);
                        return false;
                    }
                }

                return CharacterProfileCaptureBoundary.TryCapture(characterHandle, player, isCurrentAttempt,
                    (capturedData, capturedSave, canCapture) =>
                {
                    BaseCharacterComponent character = player.components?.character;
                    if (!canCapture()) return false;
                    Item overhead = character != null && character.has_overhead
                        ? character.GetOverheadItem()
                        : null;
                    if (!canCapture()) return false;
                    return CaptureFromPlayerState(
                        capturedData, capturedSave, player.transform.localPosition, overhead,
                        characterHandle, useLocalAppearanceDefault: false,
                        canCapture: canCapture,
                        captureCampaignValues: captureCampaignValues,
                        expectedOwnerResiduals: expectedOwnerResiduals,
                        mixedStatBinding: mixedStatBinding);
                });
            }

            public void SaveScoped(string path, Func<bool> canWrite)
            {
                if (string.IsNullOrEmpty(path))
                    return;

                void RequireWriteAuthority()
                {
                    if (canWrite == null || !canWrite() || !CharacterCosmeticsState.EnsureCoverage())
                        throw new InvalidOperationException("character profile commit authority was superseded");
                }
                RequireWriteAuthority();

                if (!EnsureRecordManifestCoverage())
                {
                    throw new InvalidDataException(
                        "character profile fields are not covered by the manifest");
                }

                // A format-14 record cannot silently fall back to a machine
                // preset on its next load. Check before touching any artifact.
                if (cosmeticsState == null)
                    throw new InvalidDataException("character appearance was not captured");
                byte[] appearanceBytes = cosmeticsState.ToBytes();
                if (appearanceBytes == null)
                    throw new InvalidDataException("character appearance fields are not covered by the manifest");
                if (toolbarState == null)
                    throw new InvalidDataException("character toolbar was not captured");
                // Current frames always contain a position. A migrated record
                // that never owned one must be installed and captured first,
                // not silently upgraded with placeholder (0,0,0) coordinates.
                if (!hasPosition)
                    throw new InvalidDataException("character position was not captured");

                // A reentrant replacement commit owns different staging bytes;
                // an old finally block must never delete the replacement's file.
                string tempPath = path + ".new." + Guid.NewGuid().ToString("N");
                string backupPath = path + ".backup";
                try
                {
                    RequireWriteAuthority();

                    byte[] profileRecordBytes;
                    using (var recordStream = new MemoryStream())
                    using (var writer = new BinaryWriter(recordStream))
                    {
                        WriteProfileRecord(writer,
                            ProfileWriteProjection.DurableRecord,
                            characterSteamId, appearanceBytes);
                        writer.Flush();
                        if (recordStream.Length > MaxProfileBytes)
                            throw new InvalidDataException("profile file exceeds its byte bound");
                        profileRecordBytes = recordStream.ToArray();
                    }

                    byte[] storageBytes = profileRecordBytes;
                    if (sourceCapsuleCustody != null)
                    {
                        if (sourceCapsuleCustody.OwnerSteamId != characterSteamId)
                            throw new InvalidDataException(
                                "source capsule custody belongs to another character");
                        if (!CampaignCharacterProfileEnvelope.TryEncode(
                                profileRecordBytes,
                                sourceCapsuleCustody.GetEncodedBytes(),
                                out _, out storageBytes,
                                out CampaignCharacterProfileEnvelopeFailure envelopeFailure))
                            throw new InvalidDataException(
                                "source capsule custody could not be retained (" +
                                envelopeFailure + ")");
                    }
                    if (storageBytes == null || storageBytes.Length > MaxProfileStorageBytes)
                        throw new InvalidDataException("profile storage envelope exceeds its byte bound");

                    // The canonical record and optional capsule envelope are
                    // frozen before opening the staging file.
                    RequireWriteAuthority();

                    using (var stream = new FileStream(
                        tempPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        4096,
                        FileOptions.SequentialScan))
                    {
                        stream.Write(storageBytes, 0, storageBytes.Length);
                        stream.Flush(true);
                    }

                    // Encoding and manifest diagnostics can invoke callbacks.
                    // Refuse before publishing or changing an existing backup.
                    RequireWriteAuthority();

                    if (File.Exists(path))
                    {
                        try
                        {
                            File.Replace(tempPath, path, backupPath, true);
                        }
                        catch (PlatformNotSupportedException)
                        {
                            ReplaceWithBackupFallback(tempPath, path, backupPath, RequireWriteAuthority);
                        }
                        catch (IOException)
                        {
                            ReplaceWithBackupFallback(tempPath, path, backupPath, RequireWriteAuthority);
                        }
                    }
                    else
                    {
                        File.Move(tempPath, path);
                    }
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch
                    {
                        // Unique staging is never selected as a committed record.
                    }
                }
            }

            public static JoinerProfile LoadResilient(string path)
            {
                JoinerProfile profile = Load(path);
                if (profile != null || string.IsNullOrEmpty(path))
                    return profile;

                string backupPath = path + ".backup";
                profile = Load(backupPath);
                if (profile != null)
                {
                    CoopMod.Logger.LogWarning(
                        $"[JoinerProfile] Recovered profile from backup " +
                        $"'{Path.GetFileName(backupPath)}'");
                }
                return profile;
            }

            private static void ReplaceWithBackupFallback(
                string tempPath,
                string path,
                string backupPath,
                Action requireWriteAuthority)
            {
                requireWriteAuthority();
                File.Copy(path, backupPath, true);
                requireWriteAuthority();
                File.Delete(path);
                File.Move(tempPath, path);
            }

            public static JoinerProfile Load(string path)
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    return null;

                try
                {
                    byte[] storageBytes;
                    using (var storageStream = new FileStream(
                               path, FileMode.Open, FileAccess.Read, FileShare.Read,
                               4096, FileOptions.SequentialScan))
                    {
                        if (!CampaignCharacterProfileStorageReader.TryRead(
                                storageStream, MaxProfileStorageBytes,
                                out storageBytes,
                                out CampaignCharacterProfileStorageReadFailure readFailure))
                            throw new InvalidDataException(
                                "profile file could not be frozen (" + readFailure + ")");
                    }
                    if (!TryDecodeLocalProfileEnvelope(storageBytes,
                            out byte[] profileRecordBytes,
                            out FrozenCampaignCharacterCapsule capsuleCustody,
                            out CampaignCharacterProfileEnvelopeFailure envelopeFailure))
                        throw new InvalidDataException(
                            "profile storage envelope is invalid (" + envelopeFailure + ")");
                    if (profileRecordBytes == null || profileRecordBytes.Length <= 0 ||
                        profileRecordBytes.Length > MaxProfileBytes)
                        throw new InvalidDataException("profile record size is invalid");

                    using (var stream = new MemoryStream(profileRecordBytes, false))
                    using (var reader = new BinaryReader(stream))
                    {
                        int version = reader.ReadInt32();
                        stream.Position = 0;
                        JoinerProfile ownershipProfile = TryReadProfile(
                            reader, false, out string ownershipError);

                        // The two development branches independently used versions
                        // 10/11: 1.2 wrote receipt strings, while 1.3 wrote personal
                        // scalars/parameters. Accept only one completely validated
                        // layout; neither candidate mutates the live character.
                        JoinerProfile receiptProfile = null;
                        if (version == 10 || version == 11)
                        {
                            stream.Position = 0;
                            receiptProfile = TryReadProfile(
                                reader, true, out string _);
                            if (ownershipProfile != null && receiptProfile != null)
                                throw new InvalidDataException(
                                    "legacy profile layout is ambiguous");
                        }
                        if (capsuleCustody != null)
                        {
                            if (ownershipProfile == null || receiptProfile != null ||
                                !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(ownershipProfile.sourceFormatVersion) ||
                                !ownershipProfile.TryAttachSourceCapsuleCustody(capsuleCustody))
                                throw new InvalidDataException(
                                    "capsule envelope is not bound to a canonical current profile record");
                            return ownershipProfile;
                        }
                        if (ownershipProfile != null)
                            return ownershipProfile;
                        if (receiptProfile != null)
                            return receiptProfile;
                        throw new InvalidDataException(ownershipError);
                    }
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        $"[JoinerProfile] Load failed: {ex.Message}");
                    return null;
                }
            }


        }
    }
}
