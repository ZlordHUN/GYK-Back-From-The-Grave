using System;
using System.IO;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        private object currentProfileCommitAttempt;

        private static bool TryNormalizeSaveIdentity(
            string hostSlot,
            string saveHash,
            out string normalizedSlot,
            out string normalizedHash)
        {
            normalizedSlot = (hostSlot ?? string.Empty).Trim();
            normalizedHash = (saveHash ?? string.Empty).Trim().ToLowerInvariant();
            if (normalizedSlot.Length > 256 ||
                normalizedHash.Length != 64)
            {
                return false;
            }

            for (int i = 0; i < normalizedHash.Length; i++)
            {
                char c = normalizedHash[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    return false;
            }
            return true;
        }

        // Pin before host/Steam/path lookups. Those lookups can reenter gameplay;
        // a snapshot taken after them could bless a replacement actor/world.
        private sealed class ProfileCommitScope
        {
            private readonly JoinerProfileManager owner;
            private readonly object commitAttempt, observedCommitAttempt, preparationAttempt;
            private bool admitted;
            private readonly CharacterHandleContinuation preparation;
            internal readonly SteamIdCharacterHandle Character;
            internal readonly WorldGameObject Player;
            internal readonly int WorldSeed;
            internal readonly string ParentSaveHash;
            private readonly int activeSeed;
            private readonly MainGame game;
            private readonly GameSave save;
            private readonly Item item;
            private readonly GameRes parameters;
            private readonly SteamLobbyManager lobby;
            private readonly OnlineCoopManager online;
            private readonly ulong session, lobbyId;
            private readonly bool requireLivePlayer;
            private CSteamID host;

            internal ProfileCommitScope(JoinerProfileManager owner, bool requireLivePlayer = true,
                bool deferCommitAdmission = false)
            {
                this.owner = owner;
                this.requireLivePlayer = requireLivePlayer;
                observedCommitAttempt = owner.currentProfileCommitAttempt;
                commitAttempt = new object();
                admitted = !deferCommitAdmission;
                if (admitted) owner.currentProfileCommitAttempt = commitAttempt;
                preparationAttempt = owner.preparedCharacterLoadAttempt;
                preparation = owner.pendingCharacterContinuation;
                Character = owner.pendingCharacterHandle;
                ParentSaveHash = owner.activeSaveHash;
                activeSeed = owner.activeWorldSeed;
                session = SteamIdCharacterResolver.SessionGeneration;
                game = MainGame.me;
                save = game?.save;
                WorldSeed = requireLivePlayer ? save?.dungeon_seed ?? -1 : activeSeed;
                Player = game?.player;
                item = Player?.data;
                parameters = item?.GetParams();
                lobby = SteamLobbyManager.Instance;
                lobbyId = lobby?.CurrentLobbyID.m_SteamID ?? 0;
                online = OnlineCoopManager.Instance;
            }

            private bool RootsCurrent()
            {
                return ReferenceEquals(Instance, owner) &&
                    ReferenceEquals(owner.currentProfileCommitAttempt, admitted ? commitAttempt : observedCommitAttempt) &&
                    ReferenceEquals(owner.preparedCharacterLoadAttempt, preparationAttempt) &&
                    ReferenceEquals(owner.pendingCharacterContinuation, preparation) &&
                    ReferenceEquals(owner.pendingCharacterHandle, Character) &&
                    (!requireLivePlayer || owner.appliedThisSession) && !owner.rejectedPreparedLoad &&
                    owner.activeSaveHash == ParentSaveHash && owner.activeWorldSeed == activeSeed &&
                    session == SteamIdCharacterResolver.SessionGeneration &&
                    (!requireLivePlayer || (MainGame.game_started && game != null && save != null && Player != null &&
                        item != null && parameters != null)) && WorldSeed >= 0 &&
                    (activeSeed < 0 || activeSeed == WorldSeed) &&
                    ReferenceEquals(MainGame.me, game) && ReferenceEquals(game?.save, save) &&
                    (!requireLivePlayer || save.dungeon_seed == WorldSeed) && ReferenceEquals(game?.player, Player) &&
                    ReferenceEquals(Player?.data, item) && ReferenceEquals(item?.GetParams(), parameters) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    lobby?.IsInLobby == true && !lobby.IsHost &&
                    lobby.CurrentLobbyID.m_SteamID == lobbyId &&
                    ReferenceEquals(OnlineCoopManager.Instance, online) &&
                    (!requireLivePlayer || (online?.IsOnlineCoopEnabled == true && !online.IsHost));
            }

            internal bool TryBindHost(CSteamID sender, bool requireSender)
            {
                if (!RootsCurrent()) return false;
                CSteamID current = GetCurrentHost();
                if (!RootsCurrent() || current == CSteamID.Nil ||
                    (requireSender && current != sender)) return false;
                host = current;
                return IsCurrent();
            }

            internal bool IsAdmitted => admitted;

            // A received message initially only observes the current attempt.
            // Rejected/invalid receipts must not cancel a valid in-flight save.
            // Revalidate the pinned roots/host after parsing, then claim the
            // commit synchronously, with no external callback between the two.
            internal bool TryAdmitCommit()
            {
                if (!IsCurrent()) return false;
                if (!admitted)
                {
                    owner.currentProfileCommitAttempt = commitAttempt;
                    admitted = true;
                }
                return true;
            }

            internal bool IsCurrent()
            {
                if (!RootsCurrent() || host == CSteamID.Nil || !IsEnabled() ||
                    !SteamIdCharacterResolver.TryResume(preparation, out var resumed, out _) ||
                    !ReferenceEquals(resumed, Character)) return false;
                if (requireLivePlayer)
                {
                    if (!SteamIdCharacterResolver.IsLocalWorldObject(Character, Player)) return false;
                }
                else if (!SteamIdCharacterResolver.TryResolveLocal(out var local, out _) ||
                    !ReferenceEquals(local, Character)) return false;
                if (!RootsCurrent() || GetCurrentHost() != host) return false;
                // Final checks are pure authority plus pinned roots: a Steam
                // callback cannot retire/rebind the entry and still pass.
                return RootsCurrent() &&
                    SteamIdCharacterResolver.TryResume(preparation, out resumed, out _) &&
                    ReferenceEquals(resumed, Character);
            }
        }

        private static bool TryEnrollFreshCharacter(SteamIdCharacterHandle characterHandle,
            string path, string prefix, string normalizedHash, Func<bool> isCurrent,
            out JoinerProfile profile, out string error)
        {
            profile = null;
            error = "The fresh character preparation was replaced before enrollment completed.";
            try
            {
                if (isCurrent == null || !isCurrent() || !EnsureRecordManifestCoverage() || !isCurrent()) return false;
                JoinerProfile candidate = JoinerProfile.CreateFreshCharacter(characterHandle, isCurrent);
                if (candidate == null || !isCurrent() || !candidate.IsBoundToCharacter(characterHandle)) return false;
                candidate.BindToRevision(normalizedHash, null, true);
                if (!isCurrent()) return false;
                candidate.SaveScoped(path, isCurrent);
                if (!isCurrent()) return false;
                EnsureEnrollmentMarker(prefix);
                if (!isCurrent()) return false;
                CoopMod.Logger.LogInfo(
                    $"[JoinerProfile] Enrolled a fresh Steam-ID character from native defaults for hash={ShortHash(normalizedHash)}");
                if (!isCurrent()) return false;
                profile = candidate;
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = "Fresh character enrollment failed: " + StateOwnershipPolicy.BoundDiagnosticKey(ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Client: process the legacy post-save revision notice. Receipt-time
        /// capture remains compatibility behavior, not an atomic checkpoint.
        /// </summary>
        public void HandleHostSaveCommit(CSteamID senderID, ref MsgReader reader)
        {
            try
            {
                var scope = new ProfileCommitScope(this, deferCommitAdmission: true);
                if (!scope.TryBindHost(senderID, requireSender: true))
                {
                    CoopMod.Logger.LogWarning("[JoinerProfile] Ignored save commit outside its active host/character scope");
                    return;
                }
                string hostSlot = reader.ReadString();
                string saveHash = reader.ReadString();
                if (reader.Remaining != 0 ||
                    !TryNormalizeSaveIdentity(hostSlot, saveHash, out string normalizedSlot, out string normalizedHash) ||
                    !scope.TryAdmitCommit())
                {
                    CoopMod.Logger.LogWarning("[JoinerProfile] Ignored malformed or superseded host save commit");
                    return;
                }

                string parentSaveHash = scope.ParentSaveHash;
                if (SaveLiveProfile(
                    normalizedSlot, normalizedHash, "legacy post-save receipt",
                    parentSaveHash, string.IsNullOrEmpty(parentSaveHash), scope))
                {
                    activeSaveHash = normalizedHash;
                    activeWorldSeed = scope.WorldSeed;
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[JoinerProfile] Failed to process host save commit: {ex.Message}");
            }
        }

        private bool SaveLiveProfile(string hostSlot, string saveHash, string reason,
            string parentSaveHash, bool isBaseline, ProfileCommitScope scope = null)
        {
            try
            {
                if (scope == null)
                {
                    scope = new ProfileCommitScope(this);
                    if (!scope.TryBindHost(CSteamID.Nil, requireSender: false)) return false;
                }
                if (!scope.IsAdmitted || !scope.IsCurrent() || parentSaveHash != scope.ParentSaveHash ||
                    isBaseline != string.IsNullOrEmpty(parentSaveHash)) return false;
                FrozenCampaignCharacterCapsule sourceCapsuleCustody =
                    activeSourceCapsuleCustody;
                if (!TryNormalizeSaveIdentity(hostSlot, saveHash,
                        out string normalizedSlot, out string normalizedHash)) return false;
                hostSlot = normalizedSlot;
                saveHash = normalizedHash;
                SteamIdCharacterHandle characterHandle = scope.Character;
                WorldGameObject player = scope.Player;
                int worldSeed = scope.WorldSeed;
                if (!EnsureRecordManifestCoverage() ||
                    !EnsurePlayerRootManifestCoverage(player.data, MainGame.me?.save) ||
                    !scope.IsCurrent()) return false;
                string path = ResolveProfilePath(hostSlot, saveHash, worldSeed, characterHandle, scope.IsCurrent);
                if (!scope.IsCurrent() || string.IsNullOrEmpty(path)) return false;
                string prefix = ResolveProfilePrefix(worldSeed, characterHandle, scope.IsCurrent);
                if (!scope.IsCurrent() || string.IsNullOrEmpty(prefix)) return false;

                LivePersonalMutationResolution mutationResolution =
                    LivePersonalMutationAuthority.TryCreateForGameRes(
                        player.data.GetParams(),
                        out LivePersonalMutationAuthority mutationAuthority,
                        out _);
                if (mutationResolution != LivePersonalMutationResolution.Authorized ||
                    mutationAuthority == null ||
                    !MixedCharacterLiveCustody.TryGetCurrent(
                        mutationAuthority,
                        out MixedCharacterLiveCustody mixedCustody, out _))
                    return false;

                bool CurrentMixedCapture() => scope.IsCurrent() &&
                    mixedCustody.IsStillCurrentPassive(allowWorldRootTransition: false);
                bool CurrentCommit() => CurrentMixedCapture() &&
                    ReferenceEquals(activeSourceCapsuleCustody, sourceCapsuleCustody);
                var profile = new JoinerProfile();
                if (!profile.CaptureFromLivePlayer(
                        player, characterHandle, mixedCustody.Campaign,
                        mixedCustody.OwnerResiduals, CurrentCommit) ||
                    !CurrentCommit()) return false;
                if (!profile.IsBoundToCharacter(characterHandle))
                {
                    CoopMod.Logger.LogError(
                        $"[JoinerProfile] Refused commit ({reason}): the captured " +
                        "record does not name this Steam-ID character");
                    return false;
                }
                profile.BindToRevision(saveHash, parentSaveHash, isBaseline);
                if (!CurrentCommit())
                    return false;
                if (sourceCapsuleCustody != null &&
                    !profile.TryAttachSourceCapsuleCustody(sourceCapsuleCustody))
                    return false;
                if (!CurrentCommit()) return false;
                // Bind the exact head this record was captured against. With no
                // independently verified head the record stays lineage-free;
                // a save hash, slot or seed is never a substitute.
                bool claimRefused = false;
                BindCapturedProfileClaim(profile, characterHandle, CurrentCommit,
                    ref claimRefused);
                if (claimRefused || !CurrentCommit()) return false;
                profile.SaveScoped(path, CurrentCommit);
                if (!CurrentCommit()) return false;
                EnsureEnrollmentMarker(prefix);
                if (!CurrentCommit()) return false;
                CoopMod.Logger.LogInfo(
                    $"[JoinerProfile] Committed saved personal state ({reason}, " +
                    $"slot='{hostSlot}', hash={ShortHash(saveHash)}, " +
                    $"parent={ShortHash(parentSaveHash)}, " +
                    $"inventory={profile.InventoryCount}, toolbelt={profile.ToolbeltCount}, " +
                    $"money={profile.Money:F2}, overhead={profile.OverheadItemId}, " +
                    $"hp={profile.Health:F2}, energy={profile.Energy:F2}, " +
                    $"{profile.ProgressDurabilitySummary}, max_stats={profile.MaximumStatsSummary}, " +
                    $"tech_points={profile.TechnologyPointsSummary}, gratitude={profile.RefugeeGratitudeSummary}, " +
                    $"effects={profile.BuffCount}, story_receipts={profile.PersonalGrantReceiptCount}, " +
                    $"parameters={profile.CharacterParameterCount}, file='{Path.GetFileName(path)}')");
                return CurrentCommit();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[JoinerProfile] Personal state commit failed ({reason}): {ex.Message}");
                return false;
            }
        }
    }
}
