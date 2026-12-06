using System;
using GraveyardKeeperCoop.Multiplayer;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        /// <summary>
        /// Applies the legacy parity lane to the exact avatar selected when
        /// this callback began. The compatibility scope keeps old property
        /// projections pinned, while exact-record checks after native calls
        /// prevent a re-entrant promotion from redirecting later writes.
        /// </summary>
        public void ApplyRemoteParityAction(
            int animState,
            int itemType,
            int globalState,
            Vector2 direction,
            bool hasOverhead,
            string overheadItemJson)
        {
            ApplySelectedRemoteParityAction(
                GetSelectedRemotePeerRecord(),
                animState,
                itemType,
                globalState,
                direction,
                hasOverhead,
                overheadItemJson,
                PoseStamp.Unknown);
        }

        /// <summary>
        /// Applies parity to the exact admission found for this peer. A legacy
        /// primary is still routed through its compatibility projection, but
        /// neither path resolves the peer again after a native callback.
        /// </summary>
        public void ApplyRemoteParityAction(
            CSteamID peer,
            int animState,
            int itemType,
            int globalState,
            Vector2 direction,
            bool hasOverhead,
            string overheadItemJson)
        {
            if (peer == CSteamID.Nil ||
                !TryGetRemotePeerRecord(
                    peer.m_SteamID,
                    out PeerSessionKey key,
                    out SecondaryRemotePeer capturedRecord) ||
                capturedRecord == null ||
                capturedRecord.Key != key ||
                capturedRecord.SteamID != peer ||
                capturedRecord.Player == null)
            {
                return;
            }

            if (remotePeerRecords != null &&
                remotePeerRecords.SelectedKey == key)
            {
                ApplySelectedRemoteParityAction(
                    capturedRecord,
                    animState,
                    itemType,
                    globalState,
                    direction,
                    hasOverhead,
                    overheadItemJson,
                    PoseStamp.Unknown);
                return;
            }

            ApplySecondaryRemoteParityAction(
                key,
                capturedRecord,
                animState,
                itemType,
                globalState,
                direction,
                hasOverhead,
                overheadItemJson,
                PoseStamp.Unknown);
        }

        private bool IsRemotePeerPresentationTargetCurrent(
            SecondaryRemotePeer record,
            PlayerComponent player,
            WorldGameObject worldObject,
            object components,
            BaseCharacterComponent character)
        {
            // Actor/admission validation can re-enter game code. Run it before
            // the last native-target check so a callback cannot replace the
            // Player/WGO/components/character after those references were
            // already certified.
            if (record != null &&
                ReferenceEquals(activeRemotePresentationRecord, record) &&
                record.RuntimePresentationGeneration !=
                    activeRemotePresentationGeneration)
            {
                return false;
            }

            if (!MainGame.game_started ||
                IsLocalRemotePresentationTarget(
                    player, worldObject, components, character) ||
                !IsRemotePeerRecordCurrent(record) || !MainGame.game_started)
                return false;

            // Admission validation may have synchronously started a newer
            // presentation for this same record. Recheck its lease before any
            // caller continues with another native write.
            if (record != null &&
                ReferenceEquals(activeRemotePresentationRecord, record) &&
                record.RuntimePresentationGeneration !=
                    activeRemotePresentationGeneration)
            {
                return false;
            }

            if (player == null || worldObject == null ||
                components == null || character == null ||
                IsLocalRemotePresentationTarget(
                    player, worldObject, components, character) ||
                !ReferenceEquals(record.Player, player) ||
                !ReferenceEquals(player.wgo, worldObject) ||
                !ReferenceEquals(worldObject.components, components) ||
                !ReferenceEquals(player.wgo?.components, components) ||
                !ReferenceEquals(worldObject.components?.character, character) ||
                !ReferenceEquals(character.wgo, worldObject))
            {
                return false;
            }

            return record == null ||
                !ReferenceEquals(activeRemotePresentationRecord, record) ||
                record.RuntimePresentationGeneration ==
                    activeRemotePresentationGeneration;
        }

        private void ApplySelectedRemoteParityAction(
            SecondaryRemotePeer capturedRecord,
            int animState,
            int itemType,
            int globalState,
            Vector2 direction,
            bool hasOverhead,
            string overheadItemJson,
            PoseStamp transported)
        {
            PlayerComponent capturedPlayer = capturedRecord?.Player;
            WorldGameObject capturedWorldObject = capturedPlayer?.wgo;
            object capturedComponents = capturedWorldObject?.components;
            BaseCharacterComponent character =
                capturedWorldObject?.components?.character;
            if (!IsOnlineCoopEnabled ||
                capturedRecord == null ||
                remotePeerRecords == null ||
                remotePeerRecords.SelectedKey != capturedRecord.Key ||
                !IsRemotePeerPresentationTargetCurrent(
                    capturedRecord,
                    capturedPlayer,
                    capturedWorldObject,
                    capturedComponents,
                    character))
            {
                return;
            }

            using (UseRemotePeerCompatibilityRecord(capturedRecord))
            {
                try
                {
                    CSteamID actor = capturedRecord.SteamID;
                    bool orderedParityApplied = ApplyOrderedParityPresentation(
                        capturedRecord.Key,
                        capturedRecord,
                        character,
                        animState,
                        itemType,
                        globalState,
                        hasOverhead,
                        overheadItemJson,
                        transported);
                    if (!IsRemotePeerPresentationTargetCurrent(
                            capturedRecord,
                            capturedPlayer,
                            capturedWorldObject,
                            capturedComponents,
                            character) || orderedParityApplied)
                    {
                        return;
                    }

                    bool holdFormation = HoldRedEyeFormationFacing(
                        actor,
                        direction);
                    if (!IsRemotePeerPresentationTargetCurrent(
                            capturedRecord,
                            capturedPlayer,
                            capturedWorldObject,
                            capturedComponents,
                            character))
                    {
                        return;
                    }

                    bool isFishing =
                        FishingPresentationSync.Instance?.IsRemoteFishing(actor) == true;
                    if (!IsRemotePeerPresentationTargetCurrent(
                            capturedRecord,
                            capturedPlayer,
                            capturedWorldObject,
                            capturedComponents,
                            character))
                    {
                        return;
                    }

                    if (holdFormation || isFishing)
                    {
                        if (holdFormation)
                        {
                            CacheHeldRemoteParityAction(
                                actor,
                                animState,
                                itemType,
                                globalState);
                            if (!IsRemotePeerPresentationTargetCurrent(
                                    capturedRecord,
                                    capturedPlayer,
                                    capturedWorldObject,
                                    capturedComponents,
                                    character))
                            {
                                return;
                            }
                        }

                        ApplyRemoteOverheadItem(
                            character,
                            hasOverhead,
                            overheadItemJson);
                        return;
                    }

                    if (direction.sqrMagnitude > 0.0001f)
                    {
                        capturedRecord.Direction = direction;
                        character.direction = direction;
                        if (!IsRemotePeerPresentationTargetCurrent(
                                capturedRecord,
                                capturedPlayer,
                                capturedWorldObject,
                                capturedComponents,
                                character))
                        {
                            return;
                        }

                        character.LookAt(direction);
                        if (!IsRemotePeerPresentationTargetCurrent(
                                capturedRecord,
                                capturedPlayer,
                                capturedWorldObject,
                                capturedComponents,
                                character))
                        {
                            return;
                        }

                        capturedRecord.AppliedDirection = direction;
                    }

                    CharAnimState previousState = capturedRecord.Animation;
                    ItemDefinition.ItemType previousItemType =
                        capturedRecord.ItemType;
                    CharAnimState incomingState = (CharAnimState)animState;
                    if (capturedRecord.ActionExplicitlyStopped &&
                        IsToolActionState(incomingState, globalState))
                    {
                        ApplyRemoteOverheadItem(
                            character,
                            hasOverhead,
                            overheadItemJson);
                        if (IsRemotePeerPresentationTargetCurrent(
                                capturedRecord,
                                capturedPlayer,
                                capturedWorldObject,
                                capturedComponents,
                                character))
                        {
                            ClearStaleToolVisual(
                                character,
                                capturedRecord.Moving);
                        }
                        return;
                    }

                    if (incomingState != CharAnimState.Idle &&
                        incomingState != CharAnimState.Walking)
                    {
                        capturedRecord.ActionExplicitlyStopped = false;
                    }
                    capturedRecord.Animation = incomingState;
                    capturedRecord.ItemType =
                        (ItemDefinition.ItemType)itemType;
                    bool actionChanged =
                        previousState != capturedRecord.Animation ||
                        previousItemType != capturedRecord.ItemType;
                    capturedRecord.ToolAnimationActive =
                        capturedRecord.Animation != CharAnimState.Idle &&
                        capturedRecord.Animation != CharAnimState.Walking;

                    int expectedGlobalState =
                        capturedRecord.Animation == CharAnimState.Tool
                            ? 100 + (int)capturedRecord.ItemType
                            : (int)capturedRecord.Animation;
                    if (globalState < 0 || globalState >= 100 ||
                        globalState != expectedGlobalState)
                    {
                        capturedRecord.ToolAnimationActive =
                            globalState != 0 && globalState != -1;
                    }

                    if (capturedRecord.ToolAnimationActive &&
                        (actionChanged ||
                         character.anim_state != capturedRecord.Animation))
                    {
                        ApplyRemoteAnimationState();
                        if (!IsRemotePeerPresentationTargetCurrent(
                                capturedRecord,
                                capturedPlayer,
                                capturedWorldObject,
                                capturedComponents,
                                character))
                        {
                            return;
                        }
                    }

                    if (capturedRecord.ToolAnimationActive &&
                        globalState != expectedGlobalState)
                    {
                        character.SetGlobalState(globalState);
                        if (!IsRemotePeerPresentationTargetCurrent(
                                capturedRecord,
                                capturedPlayer,
                                capturedWorldObject,
                                capturedComponents,
                                character))
                        {
                            return;
                        }
                    }

                    ApplyRemoteOverheadItem(
                        character,
                        hasOverhead,
                        overheadItemJson);
                }
                catch (Exception ex)
                {
                    if (ReferenceEquals(
                            activeRemotePresentationRecord,
                            capturedRecord))
                    {
                        activeRemotePresentationFailed = true;
                    }
                    CoopMod.Logger.LogWarning(
                        $"[OnlineCoopManager] Failed to apply remote parity action: {ex.Message}");
                }
            }
        }

        private void ApplySecondaryRemoteParityAction(
            PeerSessionKey capturedKey,
            SecondaryRemotePeer capturedRecord,
            int animState,
            int itemType,
            int globalState,
            Vector2 direction,
            bool hasOverhead,
            string overheadItemJson,
            PoseStamp transported)
        {
            PlayerComponent capturedPlayer = capturedRecord?.Player;
            WorldGameObject capturedWorldObject = capturedPlayer?.wgo;
            object capturedComponents = capturedWorldObject?.components;
            BaseCharacterComponent character =
                capturedWorldObject?.components?.character;
            if (!IsOnlineCoopEnabled || capturedRecord == null ||
                capturedRecord.Key != capturedKey ||
                !IsRemotePeerPresentationTargetCurrent(
                    capturedRecord,
                    capturedPlayer,
                    capturedWorldObject,
                    capturedComponents,
                    character))
            {
                return;
            }

            try
            {
                CSteamID actor = capturedRecord.SteamID;
                bool orderedParityApplied = ApplyOrderedParityPresentation(
                    capturedKey,
                    capturedRecord,
                    character,
                    animState,
                    itemType,
                    globalState,
                    hasOverhead,
                    overheadItemJson,
                    transported);
                if (!IsRemotePeerPresentationTargetCurrent(
                        capturedRecord,
                        capturedPlayer,
                        capturedWorldObject,
                        capturedComponents,
                        character) || orderedParityApplied)
                {
                    return;
                }

                bool holdFormation = HoldRedEyeFormationFacing(actor, direction);
                if (!IsRemotePeerPresentationTargetCurrent(
                        capturedRecord,
                        capturedPlayer,
                        capturedWorldObject,
                        capturedComponents,
                        character))
                {
                    return;
                }

                bool isFishing =
                    FishingPresentationSync.Instance?.IsRemoteFishing(actor) == true;
                if (!IsRemotePeerPresentationTargetCurrent(
                        capturedRecord,
                        capturedPlayer,
                        capturedWorldObject,
                        capturedComponents,
                        character))
                {
                    return;
                }

                if (holdFormation || isFishing)
                {
                    if (holdFormation)
                    {
                        CacheHeldRemoteParityAction(
                            actor,
                            animState,
                            itemType,
                            globalState);
                        if (!IsRemotePeerPresentationTargetCurrent(
                                capturedRecord,
                                capturedPlayer,
                                capturedWorldObject,
                                capturedComponents,
                                character))
                        {
                            return;
                        }
                    }

                    ApplyRemoteOverheadItem(
                        character,
                        hasOverhead,
                        overheadItemJson);
                    return;
                }

                if (direction.sqrMagnitude > 0.0001f)
                {
                    character.direction = direction;
                    if (!IsRemotePeerPresentationTargetCurrent(
                            capturedRecord,
                            capturedPlayer,
                            capturedWorldObject,
                            capturedComponents,
                            character))
                    {
                        return;
                    }

                    character.LookAt(direction);
                    if (!IsRemotePeerPresentationTargetCurrent(
                            capturedRecord,
                            capturedPlayer,
                            capturedWorldObject,
                            capturedComponents,
                            character))
                    {
                        return;
                    }
                }

                CharAnimState state = (CharAnimState)animState;
                ItemDefinition.ItemType type =
                    (ItemDefinition.ItemType)itemType;
                bool suppressStoppedTool =
                    capturedRecord.ActionExplicitlyStopped &&
                    IsToolActionState(state, globalState);
                if (!suppressStoppedTool &&
                    state != CharAnimState.Idle &&
                    state != CharAnimState.Walking)
                {
                    capturedRecord.ActionExplicitlyStopped = false;
                    character.SetAnimationState(state, type);
                    if (!IsRemotePeerPresentationTargetCurrent(
                            capturedRecord,
                            capturedPlayer,
                            capturedWorldObject,
                            capturedComponents,
                            character))
                    {
                        return;
                    }

                    int expectedGlobal = state == CharAnimState.Tool
                        ? 100 + (int)type
                        : (int)state;
                    if (globalState != expectedGlobal)
                    {
                        character.SetGlobalState(globalState);
                        if (!IsRemotePeerPresentationTargetCurrent(
                                capturedRecord,
                                capturedPlayer,
                                capturedWorldObject,
                                capturedComponents,
                                character))
                        {
                            return;
                        }
                    }
                }

                ApplyRemoteOverheadItem(
                    character,
                    hasOverhead,
                    overheadItemJson);
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(
                        activeRemotePresentationRecord,
                        capturedRecord))
                {
                    activeRemotePresentationFailed = true;
                }
                CoopMod.Logger.LogWarning(
                    $"[MultiPeer] Failed to apply parity action for " +
                    $"{capturedRecord?.SteamID.m_SteamID}: {ex.Message}");
            }
        }
    }
}
