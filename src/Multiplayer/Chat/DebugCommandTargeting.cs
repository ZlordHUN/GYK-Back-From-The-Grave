using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoopMod.Utils;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum DebugCommandTargetResolution
    {
        Resolved,
        NotFound,
        Ambiguous,
        InvalidSelector,
        Stale
    }

    /// <summary>
    /// Short-lived binding for one debug command. It pins the local issuer and
    /// one selected player incarnation to the game, save, world, online session,
    /// and native roots observed before any command-specific lookup.
    /// </summary>
    internal sealed class DebugCommandTargetReceipt
    {
        internal readonly MainGame Game;
        internal readonly GameSave Save;
        internal readonly object SaveSlot;
        internal readonly object World;
        internal readonly object WorldRoot;
        internal readonly object WorldMapPoints;
        internal readonly object TimeOfDay;
        internal readonly object Environment;
        internal readonly OnlineCoopManager Online;
        internal readonly bool OnlineEnabled;
        internal readonly SteamLobbyManager Lobby;
        internal readonly CSteamID LobbyId;
        internal readonly CSteamID LobbyOwner;
        internal readonly bool LobbyIsHost;
        internal readonly bool OnlineIsHost;
        internal readonly SteamP2PManager Transport;
        internal readonly object WorldGenerationNamespace;
        internal readonly ulong WorldGeneration;
        internal readonly WorldGameObject LocalPlayer;
        internal readonly object LocalData;
        internal readonly object LocalComponents;
        internal readonly BaseCharacterComponent LocalCharacter;
        internal readonly UnityEngine.Transform LocalTransform;
        internal readonly PlayerComponent LocalPlayerComponent;
        internal readonly ulong IssuerSteamId;
        internal readonly SteamIdCharacterHandle IssuerHandle;
        internal readonly CharacterHandleContinuation IssuerAdmission;
        internal readonly ulong IssuerSessionGeneration;

        internal readonly WorldGameObject TargetPlayer;
        internal readonly object TargetData;
        internal readonly object TargetComponents;
        internal readonly BaseCharacterComponent TargetCharacter;
        internal readonly UnityEngine.Transform TargetTransform;
        internal readonly PlayerComponent TargetComponent;
        internal readonly ulong TargetSteamId;
        internal readonly SteamIdCharacterHandle TargetHandle;
        internal readonly CharacterHandleContinuation TargetAdmission;
        internal readonly string TargetObjectId;
        internal readonly bool IsLocalTarget;

        internal DebugCommandTargetReceipt(
            MainGame game,
            GameSave save,
            object saveSlot,
            object world,
            object worldRoot,
            object worldMapPoints,
            object timeOfDay,
            object environment,
            OnlineCoopManager online,
            bool onlineEnabled,
            SteamLobbyManager lobby,
            CSteamID lobbyId,
            CSteamID lobbyOwner,
            bool lobbyIsHost,
            bool onlineIsHost,
            SteamP2PManager transport,
            object worldGenerationNamespace,
            ulong worldGeneration,
            WorldGameObject localPlayer,
            object localData,
            object localComponents,
            BaseCharacterComponent localCharacter,
            UnityEngine.Transform localTransform,
            PlayerComponent localPlayerComponent,
            ulong issuerSteamId,
            SteamIdCharacterHandle issuerHandle,
            CharacterHandleContinuation issuerAdmission,
            ulong issuerSessionGeneration,
            WorldGameObject targetPlayer,
            object targetData,
            object targetComponents,
            BaseCharacterComponent targetCharacter,
            UnityEngine.Transform targetTransform,
            PlayerComponent targetComponent,
            ulong targetSteamId,
            SteamIdCharacterHandle targetHandle,
            CharacterHandleContinuation targetAdmission,
            string targetObjectId,
            bool isLocalTarget)
        {
            Game = game;
            Save = save;
            SaveSlot = saveSlot;
            World = world;
            WorldRoot = worldRoot;
            WorldMapPoints = worldMapPoints;
            TimeOfDay = timeOfDay;
            Environment = environment;
            Online = online;
            OnlineEnabled = onlineEnabled;
            Lobby = lobby;
            LobbyId = lobbyId;
            LobbyOwner = lobbyOwner;
            LobbyIsHost = lobbyIsHost;
            OnlineIsHost = onlineIsHost;
            Transport = transport;
            WorldGenerationNamespace = worldGenerationNamespace;
            WorldGeneration = worldGeneration;
            LocalPlayer = localPlayer;
            LocalData = localData;
            LocalComponents = localComponents;
            LocalCharacter = localCharacter;
            LocalTransform = localTransform;
            LocalPlayerComponent = localPlayerComponent;
            IssuerSteamId = issuerSteamId;
            IssuerHandle = issuerHandle;
            IssuerAdmission = issuerAdmission;
            IssuerSessionGeneration = issuerSessionGeneration;
            TargetPlayer = targetPlayer;
            TargetData = targetData;
            TargetComponents = targetComponents;
            TargetCharacter = targetCharacter;
            TargetTransform = targetTransform;
            TargetComponent = targetComponent;
            TargetSteamId = targetSteamId;
            TargetHandle = targetHandle;
            TargetAdmission = targetAdmission;
            TargetObjectId = targetObjectId;
            IsLocalTarget = isLocalTarget;
        }

        internal bool IsCurrent()
        {
            return DebugCommandTargeting.IsCurrent(this);
        }
    }

    /// <summary>
    /// Resolves slash-command player selectors without retaining a global target
    /// or allowing remote avatar handles to resolve the local player.
    /// </summary>
    internal static class DebugCommandTargeting
    {
        private static readonly FieldInfo PlayingTransition = typeof(CameraTools).GetField(
            "_playing_transition",
            BindingFlags.Static | BindingFlags.NonPublic);

        private sealed class Candidate
        {
            internal ulong SteamId;
            internal WorldGameObject Player;
            internal object Data;
            internal object Components;
            internal BaseCharacterComponent Character;
            internal UnityEngine.Transform Transform;
            internal PlayerComponent Component;
            internal SteamIdCharacterHandle Handle;
            internal CharacterHandleContinuation Admission;
            internal string PersonaName;
            internal string ObjectId;
        }

        internal static bool TryCaptureLocal(
            out DebugCommandTargetReceipt receipt,
            out string failure)
        {
            receipt = null;
            failure = null;

            MainGame game = MainGame.me;
            GameSave save = game?.save;
            WorldGameObject localPlayer = game?.player;
            if (!MainGame.game_started || game == null || save == null ||
                localPlayer?.data == null || localPlayer.components?.character == null ||
                localPlayer.transform == null || TimeOfDay.me == null ||
                EnvironmentEngine.me == null)
            {
                failure = "The local player or active game is unavailable.";
                return false;
            }

            object saveSlot = game.save_slot;
            object world = game.world;
            object worldRoot = game.world_root;
            object worldMapPoints = WorldMap.gd_points;
            object timeOfDay = TimeOfDay.me;
            object environment = EnvironmentEngine.me;

            OnlineCoopManager online = OnlineCoopManager.Instance;
            bool onlineEnabled = online?.IsOnlineCoopEnabled == true;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            CSteamID lobbyId = lobby?.CurrentLobbyID ?? CSteamID.Nil;
            CSteamID lobbyOwner = CSteamID.Nil;
            bool lobbyIsHost = false;
            bool onlineIsHost = false;
            object worldGenerationNamespace = null;
            ulong worldGeneration = 0UL;
            ulong issuerSteamId = SteamManager.Initialized
                ? SteamUser.GetSteamID().m_SteamID
                : 0UL;
            SteamIdCharacterHandle issuerHandle = null;
            CharacterHandleContinuation issuerAdmission = null;
            ulong issuerSessionGeneration = 0UL;
            PlayerComponent localComponent = null;
            object localData = localPlayer.data;
            object localComponents = localPlayer.components;
            BaseCharacterComponent localCharacter = localPlayer.components.character;
            UnityEngine.Transform localTransform = localPlayer.transform;

            if (onlineEnabled)
            {
                if (!SteamManager.Initialized || issuerSteamId == 0UL ||
                    !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                        out issuerHandle,
                        out WorldGameObject canonicalLocal,
                        out CharacterHandleFailure _) ||
                    !ReferenceEquals(canonicalLocal, localPlayer) ||
                    issuerHandle.SteamId != issuerSteamId ||
                    !SteamIdCharacterResolver.TryCapture(
                        issuerHandle,
                        out issuerAdmission,
                        out CharacterHandleFailure _))
                {
                    failure = "The local Steam-ID character is unavailable.";
                    return false;
                }

                issuerSessionGeneration = issuerAdmission.SessionGeneration;
                localComponent = online.LocalPlayerComponent;
                if (localComponent == null ||
                    !ReferenceEquals(localComponent.wgo, localPlayer))
                {
                    failure = "The local Steam-ID character is unavailable.";
                    return false;
                }

                if (lobby?.IsInLobby != true || lobbyId == CSteamID.Nil ||
                    transport == null ||
                    !transport.TryGetActiveWorldGenerationNamespace(
                        out worldGenerationNamespace,
                        out worldGeneration) ||
                    worldGenerationNamespace == null || worldGeneration == 0UL)
                {
                    failure = "The online world session is not ready for a debug command.";
                    return false;
                }

                lobbyOwner = lobby.GetLobbyOwner();
                lobbyIsHost = lobby.IsHost;
                onlineIsHost = online.IsHost;
                if (lobbyOwner == CSteamID.Nil || lobbyIsHost != onlineIsHost)
                {
                    failure = "The online lobby owner is not stable enough for a debug command.";
                    return false;
                }
            }

            if (!AmbientActorIsLocal(issuerHandle, issuerSteamId, onlineEnabled))
            {
                failure = "The command issuer is not the current local player.";
                return false;
            }

            receipt = new DebugCommandTargetReceipt(
                game,
                save,
                saveSlot,
                world,
                worldRoot,
                worldMapPoints,
                timeOfDay,
                environment,
                online,
                onlineEnabled,
                lobby,
                lobbyId,
                lobbyOwner,
                lobbyIsHost,
                onlineIsHost,
                transport,
                worldGenerationNamespace,
                worldGeneration,
                localPlayer,
                localData,
                localComponents,
                localCharacter,
                localTransform,
                localComponent,
                issuerSteamId,
                issuerHandle,
                issuerAdmission,
                issuerSessionGeneration,
                localPlayer,
                localData,
                localComponents,
                localCharacter,
                localTransform,
                localComponent,
                issuerSteamId,
                issuerHandle,
                issuerAdmission,
                localPlayer.obj_id,
                isLocalTarget: true);

            if (!IsCurrent(receipt))
            {
                receipt = null;
                failure = "The local player or game session changed during target capture.";
                return false;
            }

            return true;
        }

        internal static bool TryResolvePlayer(
            DebugCommandTargetReceipt issuer,
            string selector,
            out DebugCommandTargetReceipt selected,
            out DebugCommandTargetResolution result,
            out string failure)
        {
            selected = null;
            result = DebugCommandTargetResolution.NotFound;
            failure = null;
            if (!IsCurrent(issuer))
            {
                result = DebugCommandTargetResolution.Stale;
                failure = "The command's local player or game session changed.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(selector))
            {
                result = DebugCommandTargetResolution.InvalidSelector;
                failure = "A player selector is required.";
                return false;
            }
            if (selector.Length > 64)
            {
                result = DebugCommandTargetResolution.InvalidSelector;
                failure = "The player selector is too long.";
                return false;
            }
            for (int i = 0; i < selector.Length; i++)
            {
                if (char.IsControl(selector[i]))
                {
                    result = DebugCommandTargetResolution.InvalidSelector;
                    failure = "The player selector contains a control character.";
                    return false;
                }
            }

            if (TryParseSteamSelector(selector, out ulong exactSteamId))
            {
                if (exactSteamId == 0UL)
                {
                    result = DebugCommandTargetResolution.InvalidSelector;
                    failure = "Use /tp <player> or /tp steam:<64-bit Steam ID>.";
                    return false;
                }

                List<Candidate> exactCandidates = GetCandidates(issuer, out bool current);
                if (!current)
                {
                    result = DebugCommandTargetResolution.Stale;
                    failure = "The player roster changed during target lookup.";
                    return false;
                }

                for (int i = 0; i < exactCandidates.Count; i++)
                {
                    Candidate candidate = exactCandidates[i];
                    if (candidate.SteamId != exactSteamId)
                        continue;

                    selected = CreateSelected(issuer, candidate);
                    if (!IsCurrent(selected))
                    {
                        selected = null;
                        result = DebugCommandTargetResolution.Stale;
                        failure = "That player's current admission or avatar changed.";
                        return false;
                    }

                    result = DebugCommandTargetResolution.Resolved;
                    return true;
                }

                if (issuer.OnlineEnabled &&
                    SteamIdCharacterResolver.TryResolve(
                        exactSteamId,
                        out SteamIdCharacterHandle admitted,
                        out CharacterHandleFailure _) &&
                    admitted.SteamId != issuer.IssuerSteamId)
                {
                    result = DebugCommandTargetResolution.Stale;
                    failure = "That player's avatar is not ready in the current world.";
                    return false;
                }

                result = DebugCommandTargetResolution.NotFound;
                failure = "Player not found: " + selector;
                return false;
            }

            if (selector.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
            {
                result = DebugCommandTargetResolution.InvalidSelector;
                failure = "Use a 64-bit Steam ID after steam:.";
                return false;
            }

            List<Candidate> candidates = GetCandidates(issuer, out bool rosterCurrent);
            if (!rosterCurrent || !IsCurrent(issuer))
            {
                result = DebugCommandTargetResolution.Stale;
                failure = "The player roster or local session changed during target lookup.";
                return false;
            }

            Candidate match = null;
            int matches = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                Candidate candidate = candidates[i];
                if (!Matches(candidate.PersonaName, selector) &&
                    !Matches(candidate.ObjectId, selector))
                    continue;
                match = candidate;
                matches++;
            }

            if (matches > 1)
            {
                result = DebugCommandTargetResolution.Ambiguous;
                failure = "That player name or character ID is ambiguous; use " +
                          "steam:<64-bit Steam ID>.";
                return false;
            }
            if (match == null)
            {
                result = DebugCommandTargetResolution.NotFound;
                failure = "Player not found: " + selector;
                return false;
            }

            selected = CreateSelected(issuer, match);
            if (!IsCurrent(selected))
            {
                selected = null;
                result = DebugCommandTargetResolution.Stale;
                failure = "That player's current admission or avatar changed.";
                return false;
            }

            result = DebugCommandTargetResolution.Resolved;
            return true;
        }

        internal static string[] GetCompletionSelectors()
        {
            if (!TryCaptureLocal(out DebugCommandTargetReceipt issuer, out _))
                return new string[0];

            List<Candidate> candidates = GetCandidates(issuer, out bool current);
            if (!current || !IsCurrent(issuer))
                return new string[0];

            var completions = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < candidates.Count; i++)
            {
                Candidate candidate = candidates[i];
                DebugCommandTargetReceipt selected = CreateSelected(issuer, candidate);
                if (IsCurrent(selected) &&
                    CountMatchingCandidates(candidates, candidate.PersonaName) == 1)
                    AddUniqueCompletion(completions, seen, candidate.PersonaName);
                if (IsCurrent(selected) &&
                    CountMatchingCandidates(candidates, candidate.ObjectId) == 1)
                    AddUniqueCompletion(completions, seen, candidate.ObjectId);
                if (IsCurrent(selected) && candidate.SteamId != 0UL)
                    AddUniqueCompletion(
                        completions,
                        seen,
                        "steam:" + candidate.SteamId.ToString(CultureInfo.InvariantCulture));
            }

            return completions.ToArray();
        }

        internal static bool TryGetCurrentLocalPlayer(
            DebugCommandTargetReceipt receipt,
            out WorldGameObject player)
        {
            player = null;
            if (!IsCurrent(receipt) || receipt == null)
                return false;
            player = receipt.LocalPlayer;
            return true;
        }

        internal static bool IsTeleportAvailable(
            DebugCommandTargetReceipt receipt,
            out string failure)
        {
            return IsTeleportAvailable(
                receipt,
                CameraTools.pro_cam,
                CameraTools.cinematics,
                out failure);
        }

        internal static bool IsTeleportAvailable(
            DebugCommandTargetReceipt receipt,
            object expectedCamera,
            object expectedCinematics,
            out string failure)
        {
            failure = null;
            if (!IsCurrent(receipt))
            {
                failure = "The command's player or game session changed.";
                return false;
            }

            if (expectedCamera == null || expectedCinematics == null ||
                !ReferenceEquals(CameraTools.pro_cam, expectedCamera) ||
                !ReferenceEquals(CameraTools.cinematics, expectedCinematics))
            {
                failure = "Teleport is unavailable because the native camera controller changed.";
                return false;
            }

            if (!TryReadCinematicsPlaying(expectedCinematics, out bool cinematicsPlaying) ||
                cinematicsPlaying)
            {
                failure = "Teleport is unavailable during an active native cinematic.";
                return false;
            }

            WorldGameObject localPlayer = receipt.LocalPlayer;
            BaseCharacterComponent character = receipt.LocalCharacter;
            bool transitionActive;
            try
            {
                transitionActive = PlayingTransition == null ||
                                  (bool)PlayingTransition.GetValue(null);
            }
            catch
            {
                transitionActive = true;
            }

            if (localPlayer == null || character == null || localPlayer.dont_update ||
                !character.control_enabled || transitionActive ||
                GraveyardKeeperCoop.Patches.CutsceneSyncPatches.HasActiveDebugTeleportConflict)
            {
                failure = "Teleport is unavailable during the current transition or camera sequence.";
                return false;
            }

            if (!IsCurrent(receipt))
            {
                failure = "The command's player or game session changed.";
                return false;
            }

            // `IsCurrent` performs a Steam identity query. Recheck native camera
            // ownership and cinematic state after it, since that boundary may
            // synchronously run callbacks which replace either controller.
            if (!ReferenceEquals(CameraTools.pro_cam, expectedCamera) ||
                !ReferenceEquals(CameraTools.cinematics, expectedCinematics) ||
                !TryReadCinematicsPlaying(expectedCinematics, out cinematicsPlaying) ||
                cinematicsPlaying)
            {
                failure = "Teleport is unavailable because the camera or cinematic state changed.";
                return false;
            }

            return true;
        }

        private static bool TryReadCinematicsPlaying(object cinematics, out bool isPlaying)
        {
            isPlaying = true;
            if (cinematics == null)
                return false;

            try
            {
                PropertyInfo isPlayingProperty = cinematics.GetType().GetProperty(
                    "IsPlaying",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (isPlayingProperty == null || isPlayingProperty.PropertyType != typeof(bool) ||
                    isPlayingProperty.GetIndexParameters().Length != 0 ||
                    isPlayingProperty.GetGetMethod(nonPublic: true) == null)
                    return false;

                isPlaying = (bool)isPlayingProperty.GetValue(cinematics, null);
                return true;
            }
            catch
            {
                isPlaying = true;
                return false;
            }
        }

        internal static bool IsCurrent(DebugCommandTargetReceipt receipt)
        {
            if (!IsIssuerAndWorldCurrent(receipt))
                return false;

            PlayerComponent currentTargetComponent = null;
            if (!receipt.IsLocalTarget)
            {
                if (!receipt.OnlineEnabled || receipt.TargetSteamId == 0UL ||
                    receipt.TargetSteamId == receipt.IssuerSteamId ||
                    receipt.TargetHandle == null || receipt.TargetAdmission == null ||
                    receipt.TargetComponent == null || receipt.TargetPlayer == null ||
                    !TargetAdmissionIsCurrent(receipt))
                    return false;

                currentTargetComponent = receipt.Online.GetRemotePlayerComponent(
                    new CSteamID(receipt.TargetSteamId));

                // Remote component resolution can consult lobby membership and
                // current peer state. Revalidate the issuer/session after that
                // boundary, then make Steam identity the last native query.
                if (!IsIssuerAndWorldCurrent(receipt))
                    return false;
            }

            if (!IsCurrentSteamIdentity(receipt))
                return false;

            // This final fence contains only exact object/field reads and the
            // in-memory admission registry. It deliberately follows every
            // callback-capable Steam/lobby/remote lookup above.
            return IsPassiveReceiptFence(receipt, currentTargetComponent);
        }

        private static bool IsIssuerAndWorldCurrent(
            DebugCommandTargetReceipt receipt)
        {
            if (!HasExactIssuerRoots(receipt))
                return false;

            if (!receipt.OnlineEnabled)
            {
                return receipt.LobbyOwner == CSteamID.Nil &&
                       !receipt.LobbyIsHost && !receipt.OnlineIsHost &&
                       receipt.WorldGenerationNamespace == null &&
                       receipt.WorldGeneration == 0UL &&
                       AmbientActorIsLocal(null, receipt.IssuerSteamId, onlineEnabled: false);
            }

            if (receipt.Lobby?.IsInLobby != true ||
                receipt.Online.IsHost != receipt.OnlineIsHost ||
                receipt.Lobby.IsHost != receipt.LobbyIsHost ||
                receipt.LobbyIsHost != receipt.OnlineIsHost ||
                !IsWorldGenerationCurrent(receipt))
                return false;

            CSteamID currentOwner = receipt.Lobby.GetLobbyOwner();
            return currentOwner == receipt.LobbyOwner && currentOwner != CSteamID.Nil &&
                   HasExactIssuerRoots(receipt);
        }

        private static bool HasExactIssuerRoots(DebugCommandTargetReceipt receipt)
        {
            if (receipt == null || !MainGame.game_started ||
                !ReferenceEquals(MainGame.me, receipt.Game) ||
                !ReferenceEquals(receipt.Game?.save, receipt.Save) ||
                !ReferenceEquals(receipt.Game?.save_slot, receipt.SaveSlot) ||
                !ReferenceEquals(receipt.Game?.world, receipt.World) ||
                !ReferenceEquals(receipt.Game?.world_root, receipt.WorldRoot) ||
                !ReferenceEquals(WorldMap.gd_points, receipt.WorldMapPoints) ||
                !ReferenceEquals(TimeOfDay.me, receipt.TimeOfDay) ||
                !ReferenceEquals(EnvironmentEngine.me, receipt.Environment) ||
                !ReferenceEquals(OnlineCoopManager.Instance, receipt.Online) ||
                (receipt.Online?.IsOnlineCoopEnabled == true) != receipt.OnlineEnabled ||
                !ReferenceEquals(SteamLobbyManager.Instance, receipt.Lobby) ||
                (receipt.Lobby?.CurrentLobbyID ?? CSteamID.Nil) != receipt.LobbyId ||
                !ReferenceEquals(SteamP2PManager.Instance, receipt.Transport) ||
                !ReferenceEquals(receipt.Game?.player, receipt.LocalPlayer) ||
                !ReferenceEquals(receipt.LocalPlayer?.data, receipt.LocalData) ||
                !ReferenceEquals(receipt.LocalPlayer?.components, receipt.LocalComponents) ||
                !ReferenceEquals(receipt.LocalPlayer?.components?.character, receipt.LocalCharacter) ||
                !ReferenceEquals(receipt.LocalPlayer?.transform, receipt.LocalTransform))
                return false;

            if (!receipt.OnlineEnabled)
                return receipt.LocalPlayerComponent == null;

            return receipt.Lobby?.IsInLobby == true &&
                   receipt.Lobby.IsHost == receipt.LobbyIsHost &&
                   receipt.Online.IsHost == receipt.OnlineIsHost &&
                   receipt.LobbyIsHost == receipt.OnlineIsHost &&
                   receipt.Transport.TryGetActiveWorldGenerationNamespace(
                       out object currentNamespace,
                       out ulong currentGeneration) &&
                   ReferenceEquals(currentNamespace, receipt.WorldGenerationNamespace) &&
                   currentGeneration == receipt.WorldGeneration && currentGeneration != 0UL &&
                   ReferenceEquals(receipt.Online.LocalPlayerComponent, receipt.LocalPlayerComponent) &&
                   ReferenceEquals(receipt.LocalPlayerComponent?.wgo, receipt.LocalPlayer);
        }

        private static bool TargetAdmissionIsCurrent(DebugCommandTargetReceipt receipt)
        {
            return ReferenceEquals(receipt.TargetComponent.wgo, receipt.TargetPlayer) &&
                   ReferenceEquals(receipt.TargetPlayer.data, receipt.TargetData) &&
                   ReferenceEquals(receipt.TargetPlayer.components, receipt.TargetComponents) &&
                   ReferenceEquals(receipt.TargetPlayer.components?.character, receipt.TargetCharacter) &&
                   ReferenceEquals(receipt.TargetPlayer.transform, receipt.TargetTransform) &&
                   string.Equals(receipt.TargetPlayer.obj_id, receipt.TargetObjectId, StringComparison.Ordinal) &&
                   SteamIdCharacterResolver.TryResume(
                       receipt.TargetAdmission,
                       out SteamIdCharacterHandle currentTarget,
                       out CharacterHandleFailure _) &&
                   ReferenceEquals(currentTarget, receipt.TargetHandle) &&
                   currentTarget.SteamId == receipt.TargetSteamId;
        }

        private static bool IsPassiveReceiptFence(
            DebugCommandTargetReceipt receipt,
            PlayerComponent currentTargetComponent)
        {
            if (!HasExactIssuerRoots(receipt))
                return false;

            if (receipt.OnlineEnabled)
            {
                if (receipt.IssuerHandle == null || receipt.IssuerAdmission == null ||
                    receipt.IssuerSteamId == 0UL ||
                    !SteamIdCharacterResolver.IsPassivelyCurrent(
                        receipt.IssuerHandle,
                        receipt.IssuerAdmission,
                        receipt.IssuerSessionGeneration) ||
                    receipt.IssuerHandle.SteamId != receipt.IssuerSteamId ||
                    !AmbientActorIsLocal(
                        receipt.IssuerHandle,
                        receipt.IssuerSteamId,
                        onlineEnabled: true))
                    return false;
            }
            else if (receipt.IssuerHandle != null || receipt.IssuerAdmission != null ||
                     !AmbientActorIsLocal(null, receipt.IssuerSteamId, onlineEnabled: false))
            {
                return false;
            }

            if (receipt.IsLocalTarget)
            {
                return ReferenceEquals(receipt.TargetPlayer, receipt.LocalPlayer) &&
                       receipt.TargetSteamId == receipt.IssuerSteamId &&
                       ReferenceEquals(receipt.TargetData, receipt.LocalData) &&
                       ReferenceEquals(receipt.TargetComponents, receipt.LocalComponents) &&
                       ReferenceEquals(receipt.TargetCharacter, receipt.LocalCharacter) &&
                       ReferenceEquals(receipt.TargetTransform, receipt.LocalTransform) &&
                       string.Equals(receipt.TargetPlayer.obj_id, receipt.TargetObjectId, StringComparison.Ordinal) &&
                       ReferenceEquals(receipt.TargetHandle, receipt.IssuerHandle) &&
                       ReferenceEquals(receipt.TargetAdmission, receipt.IssuerAdmission);
            }

            return receipt.OnlineEnabled &&
                   ReferenceEquals(currentTargetComponent, receipt.TargetComponent) &&
                   TargetAdmissionIsCurrent(receipt);
        }

        private static bool IsWorldGenerationCurrent(
            DebugCommandTargetReceipt receipt)
        {
            if (!receipt.OnlineEnabled)
                return receipt.WorldGenerationNamespace == null &&
                       receipt.WorldGeneration == 0UL;

            return receipt.Transport != null &&
                   receipt.Transport.TryGetActiveWorldGenerationNamespace(
                       out object currentNamespace,
                       out ulong currentGeneration) &&
                   currentGeneration != 0UL &&
                   currentGeneration == receipt.WorldGeneration &&
                   ReferenceEquals(currentNamespace, receipt.WorldGenerationNamespace);
        }

        private static bool IsCurrentSteamIdentity(DebugCommandTargetReceipt receipt)
        {
            if (receipt == null)
                return false;
            if (receipt.IssuerSteamId == 0UL)
                return !SteamManager.Initialized;
            return SteamManager.Initialized &&
                   SteamUser.GetSteamID().m_SteamID == receipt.IssuerSteamId;
        }

        private static bool AmbientActorIsLocal(
            SteamIdCharacterHandle expectedHandle,
            ulong expectedSteamId,
            bool onlineEnabled)
        {
            if (!CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle current,
                    out CharacterHandleFailure failure))
            {
                return failure == CharacterHandleFailure.MissingActorContext;
            }

            return onlineEnabled
                ? ReferenceEquals(current, expectedHandle)
                : current.SteamId == expectedSteamId;
        }

        private static List<Candidate> GetCandidates(
            DebugCommandTargetReceipt issuer,
            out bool current)
        {
            current = IsCurrent(issuer);
            var candidates = new List<Candidate>();
            if (!current)
                return candidates;

            Candidate local = CaptureLocalCandidate(issuer, out current);
            if (!current || local == null)
                return candidates;
            candidates.Add(local);

            if (!issuer.OnlineEnabled)
                return candidates;

            List<KeyValuePair<CSteamID, PlayerComponent>> remotes =
                issuer.Online.GetRemotePlayersSnapshot();
            if (!IsCurrent(issuer))
            {
                current = false;
                return candidates;
            }

            for (int i = 0; i < remotes.Count; i++)
            {
                CSteamID steamId = remotes[i].Key;
                PlayerComponent component = remotes[i].Value;
                if (steamId == CSteamID.Nil || steamId.m_SteamID == issuer.IssuerSteamId ||
                    component?.wgo == null)
                    continue;

                if (!SteamIdCharacterResolver.TryResolve(
                        steamId,
                        out SteamIdCharacterHandle handle,
                        out CharacterHandleFailure _) ||
                    !SteamIdCharacterResolver.TryCapture(
                        handle,
                        out CharacterHandleContinuation admission,
                        out CharacterHandleFailure _))
                    continue;

                WorldGameObject player = component.wgo;
                if (!IsCurrent(issuer))
                {
                    current = false;
                    return candidates;
                }

                object data = player?.data;
                object components = player?.components;
                BaseCharacterComponent character = player?.components?.character;
                UnityEngine.Transform transform = player?.transform;
                string objectId = player?.obj_id;
                if (!IsCurrent(issuer))
                {
                    current = false;
                    return candidates;
                }
                if (data == null || character == null || transform == null)
                    continue;

                string persona = SteamFriends.GetFriendPersonaName(steamId);
                if (!IsCurrent(issuer))
                {
                    current = false;
                    return candidates;
                }

                var candidate = new Candidate
                {
                    SteamId = steamId.m_SteamID,
                    Player = player,
                    Data = data,
                    Components = components,
                    Character = character,
                    Transform = transform,
                    Component = component,
                    Handle = handle,
                    Admission = admission,
                    PersonaName = persona,
                    ObjectId = objectId
                };
                // Keep this captured entry even if the native name lookup made it
                // stale. A matching selector must be refused rather than silently
                // resolving to a replacement admission or avatar.
                candidates.Add(candidate);
            }

            current = IsCurrent(issuer);
            return candidates;
        }

        private static Candidate CaptureLocalCandidate(
            DebugCommandTargetReceipt issuer,
            out bool current)
        {
            current = IsCurrent(issuer);
            if (!current)
                return null;

            string persona = SteamHelper.GetLocalPlayerName();
            if (!IsCurrent(issuer))
            {
                current = false;
                return null;
            }

            string objectId = issuer.LocalPlayer.obj_id;
            if (!IsCurrent(issuer))
            {
                current = false;
                return null;
            }

            return new Candidate
            {
                SteamId = issuer.IssuerSteamId,
                Player = issuer.LocalPlayer,
                Data = issuer.LocalData,
                Components = issuer.LocalComponents,
                Character = issuer.LocalCharacter,
                Transform = issuer.LocalTransform,
                Component = issuer.LocalPlayerComponent,
                Handle = issuer.IssuerHandle,
                Admission = issuer.IssuerAdmission,
                PersonaName = persona,
                ObjectId = objectId
            };
        }

        private static DebugCommandTargetReceipt CreateSelected(
            DebugCommandTargetReceipt issuer,
            Candidate candidate)
        {
            if (candidate == null || !IsCurrent(issuer))
                return null;
            bool local = candidate.SteamId == issuer.IssuerSteamId &&
                         ReferenceEquals(candidate.Player, issuer.LocalPlayer);
            return new DebugCommandTargetReceipt(
                issuer.Game,
                issuer.Save,
                issuer.SaveSlot,
                issuer.World,
                issuer.WorldRoot,
                issuer.WorldMapPoints,
                issuer.TimeOfDay,
                issuer.Environment,
                issuer.Online,
                issuer.OnlineEnabled,
                issuer.Lobby,
                issuer.LobbyId,
                issuer.LobbyOwner,
                issuer.LobbyIsHost,
                issuer.OnlineIsHost,
                issuer.Transport,
                issuer.WorldGenerationNamespace,
                issuer.WorldGeneration,
                issuer.LocalPlayer,
                issuer.LocalData,
                issuer.LocalComponents,
                issuer.LocalCharacter,
                issuer.LocalTransform,
                issuer.LocalPlayerComponent,
                issuer.IssuerSteamId,
                issuer.IssuerHandle,
                issuer.IssuerAdmission,
                issuer.IssuerSessionGeneration,
                candidate.Player,
                candidate.Data,
                candidate.Components,
                candidate.Character,
                candidate.Transform,
                candidate.Component,
                candidate.SteamId,
                candidate.Handle,
                candidate.Admission,
                candidate.ObjectId,
                local);
        }

        private static bool TryParseSteamSelector(
            string selector,
            out ulong steamId)
        {
            steamId = 0UL;
            if (selector == null ||
                !selector.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
                return false;

            string value = selector.Substring("steam:".Length);
            bool parsed = ulong.TryParse(
                value,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out steamId);
            if (!parsed)
                steamId = 0UL;
            return true;
        }

        private static int CountMatchingCandidates(
            List<Candidate> candidates,
            string identity)
        {
            if (string.IsNullOrWhiteSpace(identity))
                return 0;
            int count = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                Candidate candidate = candidates[i];
                if (Matches(candidate.PersonaName, identity) ||
                    Matches(candidate.ObjectId, identity))
                    count++;
            }
            return count;
        }

        private static bool Matches(string candidate, string selector)
        {
            return !string.IsNullOrEmpty(candidate) &&
                   string.Equals(candidate, selector, StringComparison.OrdinalIgnoreCase);
        }

        private static void AddUniqueCompletion(
            List<string> completions,
            HashSet<string> seen,
            string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.IndexOf('"') >= 0)
                return;
            for (int i = 0; i < value.Length; i++)
            {
                if (char.IsControl(value[i]))
                    return;
            }
            if (seen.Add(value))
                completions.Add(value);
        }
    }
}
