using System;
using GraveyardKeeperCoop.Multiplayer;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Exact avatar/native target captured when an authenticated parity snapshot
    /// enters application. It intentionally remains opaque to the receiver.
    /// </summary>
    internal sealed class RemotePlayerPresentationTarget
    {
        internal readonly object ManagerIdentity;
        internal readonly object RecordIdentity;
        internal readonly CSteamID Actor;
        internal readonly PeerSessionKey Key;
        internal readonly PlayerComponent Player;
        internal readonly WorldGameObject WorldObject;
        internal readonly object ComponentsIdentity;
        internal readonly BaseCharacterComponent Character;
        internal readonly object ToolIdentity;
        internal readonly object AttackIdentity;
        internal readonly ulong PresentationGeneration;

        internal RemotePlayerPresentationTarget(
            object managerIdentity,
            object recordIdentity,
            CSteamID actor,
            PeerSessionKey key,
            PlayerComponent player,
            WorldGameObject worldObject,
            object componentsIdentity,
            BaseCharacterComponent character,
            object toolIdentity,
            object attackIdentity,
            ulong presentationGeneration)
        {
            ManagerIdentity = managerIdentity;
            RecordIdentity = recordIdentity;
            Actor = actor;
            Key = key;
            Player = player;
            WorldObject = worldObject;
            ComponentsIdentity = componentsIdentity;
            Character = character;
            ToolIdentity = toolIdentity;
            AttackIdentity = attackIdentity;
            PresentationGeneration = presentationGeneration;
        }
    }

    public partial class OnlineCoopManager
    {
        private SecondaryRemotePeer activeRemotePresentationRecord;
        private ulong activeRemotePresentationGeneration;
        private bool activeRemotePresentationFailed;

        private sealed class RemotePresentationLeaseScope : IDisposable
        {
            private readonly OnlineCoopManager owner;
            private readonly SecondaryRemotePeer previousRecord;
            private readonly ulong previousGeneration;
            private readonly bool previousFailed;
            private bool disposed;

            internal RemotePresentationLeaseScope(
                OnlineCoopManager owner,
                SecondaryRemotePeer record,
                ulong generation)
            {
                this.owner = owner;
                previousRecord = owner.activeRemotePresentationRecord;
                previousGeneration = owner.activeRemotePresentationGeneration;
                previousFailed = owner.activeRemotePresentationFailed;
                owner.activeRemotePresentationRecord = record;
                owner.activeRemotePresentationGeneration = generation;
                owner.activeRemotePresentationFailed = false;
            }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                owner.activeRemotePresentationRecord = previousRecord;
                owner.activeRemotePresentationGeneration = previousGeneration;
                owner.activeRemotePresentationFailed = previousFailed;
            }
        }

        private IDisposable UseRemotePresentationLease(
            SecondaryRemotePeer record,
            ulong generation)
        {
            return new RemotePresentationLeaseScope(this, record, generation);
        }

        /// <summary>
        /// Captures the exact admitted remote avatar before campaign callbacks
        /// can replace its session, world, save, player, or native components.
        /// The returned lease is read-only until presentation is attempted.
        /// </summary>
        internal bool TryCaptureRemotePresentationTarget(
            CSteamID actor,
            out RemotePlayerPresentationTarget target)
        {
            target = null;
            if (actor == CSteamID.Nil || actor == SteamUser.GetSteamID() ||
                !IsOnlineCoopEnabled || !MainGame.game_started ||
                !ReferenceEquals(Instance, this) ||
                !TryGetRemotePeerRecord(
                    actor.m_SteamID,
                    out PeerSessionKey key,
                    out SecondaryRemotePeer record) ||
                record == null || record.Key != key || record.SteamID != actor)
            {
                return false;
            }

            PlayerComponent player = record.Player;
            WorldGameObject worldObject = player?.wgo;
            object components = worldObject?.components;
            BaseCharacterComponent character = worldObject?.components?.character;
            object tool = worldObject?.components?.tool;
            object attack = character?.attack;
            if (player == null ||
                IsLocalRemotePresentationTarget(
                    player, worldObject, components, character) ||
                worldObject == null || components == null ||
                character == null || !ReferenceEquals(character.wgo, worldObject))
            {
                return false;
            }

            var captured = new RemotePlayerPresentationTarget(
                this,
                record,
                actor,
                key,
                player,
                worldObject,
                components,
                character,
                tool,
                attack,
                record.RuntimePresentationGeneration);
            if (!IsRemotePlayerPresentationTargetCurrent(
                    captured, captured.PresentationGeneration))
            {
                return false;
            }

            target = captured;
            return true;
        }

        private bool IsLocalRemotePresentationTarget(
            PlayerComponent player,
            WorldGameObject worldObject,
            object components,
            BaseCharacterComponent character)
        {
            PlayerComponent currentLocalPlayer = localPlayer;
            WorldGameObject localWorldObject = currentLocalPlayer?.wgo;
            object localComponents = localWorldObject?.components;
            BaseCharacterComponent localCharacter =
                localWorldObject?.components?.character;
            WorldGameObject mainGamePlayer = MainGame.me?.player;
            BaseCharacterComponent mainGameCharacter = MainGame.me?.player_char;

            return ReferenceEquals(player, currentLocalPlayer) ||
                ReferenceEquals(worldObject, localWorldObject) ||
                ReferenceEquals(worldObject, mainGamePlayer) ||
                ReferenceEquals(components, localComponents) ||
                ReferenceEquals(components, mainGamePlayer?.components) ||
                ReferenceEquals(character, localCharacter) ||
                ReferenceEquals(character, mainGameCharacter) ||
                ReferenceEquals(character?.wgo, localWorldObject) ||
                ReferenceEquals(character?.wgo, mainGamePlayer);
        }

        /// <summary>
        /// Applies the ordered visual action and then stores its bounded runtime
        /// facts on the same peer record. Tool/attack/control facts are never
        /// copied into native execution fields.
        /// </summary>
        internal bool ApplyRemoteSnapshotPresentation(
            RemotePlayerPresentationTarget target,
            RemotePlayerParityPresentation presentation,
            bool applyAction)
        {
            if (presentation == null || presentation.RuntimeContext == null ||
                presentation.Sequence == 0UL ||
                presentation.TransportSessionNonce == 0UL ||
                target == null || target.Actor.m_SteamID != presentation.OriginSteamId ||
                !IsRemotePlayerPresentationTargetCurrent(
                    target, target.PresentationGeneration))
            {
                return false;
            }

            SecondaryRemotePeer record =
                target.RecordIdentity as SecondaryRemotePeer;
            if (record == null ||
                (record.HasRuntimeContext &&
                 record.RuntimeContextTransportNonce ==
                    presentation.TransportSessionNonce &&
                 presentation.Sequence <= record.RuntimeContextSequence) ||
                record.RuntimePresentationGeneration == ulong.MaxValue)
            {
                return false;
            }

            ulong generation = record.RuntimePresentationGeneration + 1UL;
            record.RuntimePresentationGeneration = generation;
            using (UseRemotePresentationLease(record, generation))
            using (UseRemotePeerCompatibilityRecord(record))
            {
                try
                {
                    if (applyAction)
                    {
                        bool selected = remotePeerRecords != null &&
                            remotePeerRecords.SelectedKey == record.Key;
                        if (selected)
                        {
                            ApplySelectedRemoteParityAction(
                                record,
                                presentation.AnimState,
                                presentation.ItemType,
                                presentation.GlobalState,
                                presentation.Direction,
                                presentation.HasOverhead,
                                presentation.OverheadItemJson,
                                PoseStamp.FromFrame(
                                    presentation.TransportSessionNonce,
                                    presentation.ActionSequence,
                                    presentation.PoseSequence,
                                    (PresentationOwner)presentation.OwnerKind));
                        }
                        else
                        {
                            ApplySecondaryRemoteParityAction(
                                record.Key,
                                record,
                                presentation.AnimState,
                                presentation.ItemType,
                                presentation.GlobalState,
                                presentation.Direction,
                                presentation.HasOverhead,
                                presentation.OverheadItemJson,
                                PoseStamp.FromFrame(
                                    presentation.TransportSessionNonce,
                                    presentation.ActionSequence,
                                    presentation.PoseSequence,
                                    (PresentationOwner)presentation.OwnerKind));
                        }
                    }

                    if (activeRemotePresentationFailed ||
                        !IsRemotePlayerPresentationTargetCurrent(
                            target, generation))
                    {
                        return false;
                    }

                    // cur_zone is a plain field on the captured remote WGO.
                    // All execution-oriented values remain passive record data.
                    target.WorldObject.cur_zone =
                        presentation.RuntimeContext.ZoneId;
                    if (!IsRemotePlayerPresentationTargetCurrent(
                            target, generation))
                    {
                        return false;
                    }

                    record.RuntimeContext = presentation.RuntimeContext;
                    record.HasRuntimeContext = true;
                    record.RuntimeContextTransportNonce =
                        presentation.TransportSessionNonce;
                    record.RuntimeContextSequence = presentation.Sequence;
                    return true;
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[OnlineCoopManager] Refused remote parity presentation " +
                        "after its exact target changed: " + ex.Message);
                    return false;
                }
            }
        }

        /// <summary>Reads only the current actor's immutable passive context.</summary>
        internal bool TryGetRemoteRuntimeContext(
            CSteamID actor,
            out RemotePlayerRuntimeContext context)
        {
            context = null;
            if (actor == CSteamID.Nil || actor == SteamUser.GetSteamID() ||
                !MainGame.game_started ||
                !TryGetRemotePeerRecord(
                    actor.m_SteamID,
                    out PeerSessionKey key,
                    out SecondaryRemotePeer record) ||
                record == null || record.Key != key || record.SteamID != actor ||
                !record.HasRuntimeContext || record.RuntimeContext == null)
            {
                return false;
            }

            PlayerComponent player = record.Player;
            WorldGameObject worldObject = player?.wgo;
            object components = worldObject?.components;
            BaseCharacterComponent character = worldObject?.components?.character;
            if (IsLocalRemotePresentationTarget(
                    player, worldObject, components, character) ||
                !IsRemotePeerRecordCurrent(record) ||
                !ReferenceEquals(record.Player, player) ||
                !ReferenceEquals(player?.wgo, worldObject) ||
                !ReferenceEquals(worldObject?.components, components) ||
                !ReferenceEquals(worldObject?.components?.character, character) ||
                IsLocalRemotePresentationTarget(
                    player, worldObject, components, character) ||
                !record.HasRuntimeContext || record.RuntimeContext == null)
            {
                return false;
            }

            context = record.RuntimeContext;
            return true;
        }

        private bool IsRemotePlayerPresentationTargetCurrent(
            RemotePlayerPresentationTarget target,
            ulong expectedGeneration)
        {
            if (target == null || !ReferenceEquals(target.ManagerIdentity, this) ||
                !ReferenceEquals(Instance, this) || !IsOnlineCoopEnabled ||
                !MainGame.game_started)
            {
                return false;
            }

            SecondaryRemotePeer record =
                target.RecordIdentity as SecondaryRemotePeer;
            if (record == null || record.Key != target.Key ||
                record.SteamID != target.Actor ||
                target.Actor == SteamUser.GetSteamID() ||
                IsLocalRemotePresentationTarget(
                    target.Player,
                    target.WorldObject,
                    target.ComponentsIdentity,
                    target.Character) ||
                record.RuntimePresentationGeneration != expectedGeneration ||
                !IsRemotePeerRecordCurrent(record) || !MainGame.game_started)
            {
                return false;
            }

            // IsRemotePeerRecordCurrent can call admission/native validation;
            // compare every captured target after that callback has returned.
            PlayerComponent player = target.Player;
            WorldGameObject worldObject = target.WorldObject;
            object components = target.ComponentsIdentity;
            BaseCharacterComponent character = target.Character;
            return ReferenceEquals(record.Player, player) &&
                ReferenceEquals(player?.wgo, worldObject) &&
                ReferenceEquals(worldObject?.components, components) &&
                ReferenceEquals(player?.wgo?.components, components) &&
                ReferenceEquals(worldObject?.components?.character, character) &&
                ReferenceEquals(worldObject?.components?.tool, target.ToolIdentity) &&
                ReferenceEquals(character?.attack, target.AttackIdentity) &&
                ReferenceEquals(character?.wgo, worldObject) &&
                !IsLocalRemotePresentationTarget(
                    player, worldObject, components, character) &&
                record.RuntimePresentationGeneration == expectedGeneration;
        }
    }
}
