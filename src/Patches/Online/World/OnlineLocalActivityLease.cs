using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// One invocation's proof that online player activity belongs to the exact
    /// admitted local character and the current game roots. This is passive
    /// continuation state; it does not select or substitute another player.
    /// </summary>
    internal sealed class OnlineLocalActivityLease
    {
        [ThreadStatic]
        private static OnlineLocalActivityInvocation currentInvocation;

        private readonly OnlineCoopManager manager;
        private readonly MainGame game;
        private readonly object save;
        private readonly object saveSlot;
        private readonly Transform worldRoot;
        private readonly PlayerComponent registeredPlayer;
        private readonly WorldGameObject worldObject;
        private readonly Item worldObjectData;
        private readonly ComponentsManager components;
        private readonly BaseCharacterComponent character;
        private readonly BaseCharacterComponent mainGameCharacter;
        private readonly InteractionComponent interaction;
        private readonly SteamP2PManager transport;
        private readonly object worldGenerationNamespace;
        private readonly ulong worldGeneration;
        private readonly SteamIdCharacterHandle handle;
        private readonly CharacterHandleContinuation admission;
        private readonly ulong sessionGeneration;

        private OnlineLocalActivityLease(
            OnlineCoopManager manager,
            MainGame game,
            object save,
            object saveSlot,
            Transform worldRoot,
            PlayerComponent registeredPlayer,
            WorldGameObject worldObject,
            Item worldObjectData,
            ComponentsManager components,
            BaseCharacterComponent character,
            BaseCharacterComponent mainGameCharacter,
            InteractionComponent interaction,
            SteamP2PManager transport,
            object worldGenerationNamespace,
            ulong worldGeneration,
            SteamIdCharacterHandle handle,
            CharacterHandleContinuation admission,
            ulong sessionGeneration)
        {
            this.manager = manager;
            this.game = game;
            this.save = save;
            this.saveSlot = saveSlot;
            this.worldRoot = worldRoot;
            this.registeredPlayer = registeredPlayer;
            this.worldObject = worldObject;
            this.worldObjectData = worldObjectData;
            this.components = components;
            this.character = character;
            this.mainGameCharacter = mainGameCharacter;
            this.interaction = interaction;
            this.transport = transport;
            this.worldGenerationNamespace = worldGenerationNamespace;
            this.worldGeneration = worldGeneration;
            this.handle = handle;
            this.admission = admission;
            this.sessionGeneration = sessionGeneration;
        }

        internal WorldGameObject WorldObject => worldObject;
        internal BaseCharacterComponent Character => character;
        internal InteractionComponent Interaction => interaction;

        internal static bool HasCurrentInvocation => GetCurrentInvocation() != null;

        internal static bool TryGetCurrentInvocation(
            WorldGameObject expectedWorldObject,
            InteractionComponent expectedInteraction,
            BaseCharacterComponent expectedCharacter,
            out OnlineLocalActivityLease lease)
        {
            lease = GetCurrentInvocation()?.Lease;
            return lease != null && lease.IsCurrent(
                expectedWorldObject, expectedInteraction, expectedCharacter);
        }

        internal static OnlineLocalActivityInvocation BeginInvocation(
            OnlineLocalActivityLease lease)
        {
            if (lease == null)
                return null;

            OnlineLocalActivityInvocation parent = GetCurrentInvocation();
            var invocation = new OnlineLocalActivityInvocation(
                lease, parent);
            currentInvocation = invocation;
            return invocation;
        }

        internal static void EndInvocation(
            OnlineLocalActivityInvocation invocation)
        {
            if (invocation == null || invocation.IsDisposed)
                return;

            invocation.MarkDisposed();
            if (ReferenceEquals(currentInvocation, invocation))
                currentInvocation = GetLiveAncestor(invocation.Parent);
        }

        private static OnlineLocalActivityInvocation GetCurrentInvocation()
        {
            currentInvocation = GetLiveAncestor(currentInvocation);
            return currentInvocation;
        }

        private static OnlineLocalActivityInvocation GetLiveAncestor(
            OnlineLocalActivityInvocation candidate)
        {
            while (candidate != null && candidate.IsDisposed)
                candidate = candidate.Parent;
            return candidate;
        }

        internal static bool TryCapture(
            OnlineCoopManager online,
            WorldGameObject expectedWorldObject,
            InteractionComponent expectedInteraction,
            BaseCharacterComponent expectedCharacter,
            out OnlineLocalActivityLease lease)
        {
            lease = null;
            if (online == null || !online.IsOnlineCoopEnabled ||
                !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                !SteamManager.Initialized)
            {
                return false;
            }

            // Pin gameplay identities before the Steam account/registry lookups;
            // those are the only calls here that can cross into native code.
            MainGame game = MainGame.me;
            if (game == null)
                return false;

            WorldGameObject worldObject = game.player;
            PlayerComponent registeredPlayer = online.LocalPlayerComponent;
            if (worldObject == null || !worldObject.is_player ||
                worldObject.gameObject == null ||
                (!ReferenceEquals(registeredPlayer, null) &&
                 registeredPlayer == null) ||
                !ReferenceEquals(expectedWorldObject, worldObject))
            {
                return false;
            }

            ComponentsManager components = worldObject.components;
            BaseCharacterComponent character = components?.character;
            InteractionComponent interaction = components?.interaction;
            if (components == null || character == null ||
                (!ReferenceEquals(interaction, null) && interaction == null) ||
                !ReferenceEquals(character.wgo, worldObject) ||
                (game.player_char != null &&
                 !ReferenceEquals(game.player_char, character)) ||
                (!ReferenceEquals(registeredPlayer, null) &&
                 !ReferenceEquals(registeredPlayer.wgo, worldObject)) ||
                (expectedInteraction != null &&
                 !ReferenceEquals(expectedInteraction, interaction)) ||
                (expectedCharacter != null &&
                 !ReferenceEquals(expectedCharacter, character)))
            {
                return false;
            }

            object save = game.save;
            object saveSlot = game.save_slot;
            Transform worldRoot = game.world_root;
            BaseCharacterComponent mainGameCharacter = game.player_char;
            Item worldObjectData = worldObject.data;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (!ReferenceEquals(transport, null) && transport == null)
                return false;

            CaptureWorldGeneration(
                transport,
                out object worldGenerationNamespace,
                out ulong worldGeneration);
            ulong sessionGeneration = SteamIdCharacterResolver.SessionGeneration;
            if (!SteamIdCharacterResolver.IsSessionActive ||
                sessionGeneration == 0UL)
            {
                return false;
            }

            CSteamID localAccount = SteamUser.GetSteamID();
            if (!IsCapturedWorldCurrent(
                    online, game, save, saveSlot, worldRoot, registeredPlayer,
                    worldObject, worldObjectData, components, character,
                    mainGameCharacter, interaction, transport,
                    worldGenerationNamespace, worldGeneration))
            {
                return false;
            }

            if (localAccount == CSteamID.Nil ||
                !SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) ||
                handle == null || handle.SteamId != localAccount.m_SteamID ||
                !SteamIdCharacterResolver.TryCapture(
                    handle,
                    out CharacterHandleContinuation admission,
                    out CharacterHandleFailure _) ||
                admission == null ||
                admission.SessionGeneration != sessionGeneration ||
                !AmbientActorIsLocal(handle) ||
                !SteamIdCharacterResolver.IsPassivelyCurrent(
                    handle, admission, sessionGeneration) ||
                !IsCapturedWorldCurrent(
                    online, game, save, saveSlot, worldRoot, registeredPlayer,
                    worldObject, worldObjectData, components, character,
                    mainGameCharacter, interaction, transport,
                    worldGenerationNamespace, worldGeneration))
            {
                return false;
            }

            lease = new OnlineLocalActivityLease(
                online, game, save, saveSlot, worldRoot, registeredPlayer,
                worldObject, worldObjectData, components, character,
                mainGameCharacter, interaction, transport,
                worldGenerationNamespace, worldGeneration, handle, admission,
                sessionGeneration);
            return true;
        }

        internal bool IsCurrent(
            WorldGameObject expectedWorldObject = null,
            InteractionComponent expectedInteraction = null,
            BaseCharacterComponent expectedCharacter = null)
        {
            return (ReferenceEquals(expectedWorldObject, null) ||
                    ReferenceEquals(expectedWorldObject, worldObject)) &&
                (ReferenceEquals(expectedInteraction, null) ||
                    ReferenceEquals(expectedInteraction, interaction)) &&
                (ReferenceEquals(expectedCharacter, null) ||
                    ReferenceEquals(expectedCharacter, character)) &&
                AmbientActorIsLocal(handle) &&
                SteamIdCharacterResolver.IsPassivelyCurrent(
                    handle, admission, sessionGeneration) &&
                IsCapturedWorldCurrent(
                    manager, game, save, saveSlot, worldRoot, registeredPlayer,
                    worldObject, worldObjectData, components, character,
                    mainGameCharacter, interaction, transport,
                    worldGenerationNamespace, worldGeneration);
        }

        private static bool AmbientActorIsLocal(
            SteamIdCharacterHandle expectedHandle)
        {
            if (!CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle current,
                    out CharacterHandleFailure failure))
            {
                return failure == CharacterHandleFailure.MissingActorContext;
            }

            return ReferenceEquals(current, expectedHandle);
        }

        private static bool IsCapturedWorldCurrent(
            OnlineCoopManager online,
            MainGame game,
            object save,
            object saveSlot,
            Transform worldRoot,
            PlayerComponent registeredPlayer,
            WorldGameObject worldObject,
            Item worldObjectData,
            ComponentsManager components,
            BaseCharacterComponent character,
            BaseCharacterComponent mainGameCharacter,
            InteractionComponent interaction,
            SteamP2PManager transport,
            object worldGenerationNamespace,
            ulong worldGeneration)
        {
            if (online == null || !online.IsOnlineCoopEnabled ||
                !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                game == null || !ReferenceEquals(MainGame.me, game) ||
                !ReferenceEquals(game.save, save) ||
                !ReferenceEquals(game.save_slot, saveSlot) ||
                !IsSameLiveUnityObject(game.world_root, worldRoot) ||
                worldObject == null || worldObject.gameObject == null ||
                !ReferenceEquals(game.player, worldObject) ||
                !worldObject.is_player ||
                !ReferenceEquals(worldObject.data, worldObjectData) ||
                !ReferenceEquals(worldObject.components, components) ||
                !ReferenceEquals(components?.character, character) ||
                !ReferenceEquals(components?.interaction, interaction) ||
                (!ReferenceEquals(interaction, null) &&
                 (interaction == null ||
                  !ReferenceEquals(interaction.wgo, worldObject))) ||
                character == null ||
                !ReferenceEquals(character.wgo, worldObject) ||
                !ReferenceEquals(game.player_char, mainGameCharacter) ||
                (!ReferenceEquals(mainGameCharacter, null) &&
                 (mainGameCharacter == null ||
                  !ReferenceEquals(mainGameCharacter, character))) ||
                !IsSameWorldGeneration(
                    SteamP2PManager.Instance, transport,
                    worldGenerationNamespace, worldGeneration))
            {
                return false;
            }

            PlayerComponent currentRegistered = online.LocalPlayerComponent;
            if (!ReferenceEquals(currentRegistered, registeredPlayer))
                return false;

            return ReferenceEquals(registeredPlayer, null) ||
                (registeredPlayer != null &&
                 ReferenceEquals(registeredPlayer.wgo, worldObject));
        }

        private static void CaptureWorldGeneration(
            SteamP2PManager transport,
            out object generationNamespace,
            out ulong generation)
        {
            generationNamespace = null;
            generation = 0UL;
            if (transport == null ||
                !transport.TryGetActiveWorldGenerationNamespace(
                    out object currentNamespace,
                    out ulong currentGeneration) ||
                currentGeneration == 0UL)
            {
                return;
            }

            generationNamespace = currentNamespace;
            generation = currentGeneration;
        }

        private static bool IsSameWorldGeneration(
            SteamP2PManager currentTransport,
            SteamP2PManager expectedTransport,
            object expectedNamespace,
            ulong expectedGeneration)
        {
            if (!ReferenceEquals(currentTransport, expectedTransport))
                return false;
            if (!ReferenceEquals(currentTransport, null) &&
                currentTransport == null)
            {
                return false;
            }

            object currentNamespace = null;
            ulong currentGeneration = 0UL;
            if (currentTransport != null &&
                currentTransport.TryGetActiveWorldGenerationNamespace(
                    out object foundNamespace,
                    out ulong foundGeneration) &&
                foundGeneration != 0UL)
            {
                currentNamespace = foundNamespace;
                currentGeneration = foundGeneration;
            }

            return ReferenceEquals(currentNamespace, expectedNamespace) &&
                currentGeneration == expectedGeneration;
        }

        private static bool IsSameLiveUnityObject(
            Transform current,
            Transform expected)
        {
            return ReferenceEquals(current, expected) &&
                (ReferenceEquals(expected, null) || expected != null);
        }
    }

    internal sealed class OnlineLocalActivityInvocation
    {
        internal readonly OnlineLocalActivityLease Lease;
        internal readonly OnlineLocalActivityInvocation Parent;
        internal bool IsDisposed { get; private set; }

        internal OnlineLocalActivityInvocation(
            OnlineLocalActivityLease lease,
            OnlineLocalActivityInvocation parent)
        {
            Lease = lease;
            Parent = parent;
        }

        internal void MarkDisposed() => IsDisposed = true;
    }
}
