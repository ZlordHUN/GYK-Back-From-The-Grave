using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class NpcVisualSync
    {
        private sealed class ReceivedPacketAdmission
        {
            internal CSteamID Sender;
            internal NpcVisualCacheOwnerReceipt Owner;
            internal bool NpcOwned;
            internal bool CutsceneOwned;
            internal object Transition;
            internal object WorldNamespace;
            internal ulong WorldGeneration;
            internal object SaveIdentity;
            internal ulong Generation;
        }

        private sealed class DetachedReceivedCacheWork
        {
            internal NpcVisualCacheRetirement Retirement;
            internal List<TargetState> States;
            internal MainGame Game;
            internal object Save;
            internal WGORegistry Registry;
        }

        private readonly NpcVisualCacheOwnership receivedCacheOwnership =
            new NpcVisualCacheOwnership();
        private ulong receivedCachePacketGeneration;

        private bool TryPrepareAndAdmitReceivedVisualPacket(
            CSteamID senderID,
            uint sequence,
            uint puppetEpoch,
            out bool remoteEpochEnded,
            out object packetAdmission)
        {
            remoteEpochEnded = false;
            packetAdmission = null;
            if (!PrepareReceivedCacheOwnership(
                    senderID,
                    out object packetWorldNamespace,
                    out ulong packetWorldGeneration,
                    out object packetSaveIdentity,
                    out bool packetCutsceneAuthorized))
            {
                return false;
            }

            NpcVisualCacheOwnerReceipt packetOwner =
                receivedCacheOwnership.Current;
            bool npcOwnedPacket = packetOwner != null &&
                packetOwner.SenderSteamId == senderID.m_SteamID;
            bool cutsceneOwnedPacket = !npcOwnedPacket &&
                packetCutsceneAuthorized;
            ulong generation = unchecked(++receivedCachePacketGeneration);
            if (generation == 0UL)
                generation = unchecked(++receivedCachePacketGeneration);
            var captured = new ReceivedPacketAdmission
            {
                Sender = senderID,
                Owner = packetOwner,
                NpcOwned = npcOwnedPacket,
                CutsceneOwned = cutsceneOwnedPacket,
                Transition = receivedCacheOwnership.Transition,
                WorldNamespace = packetWorldNamespace,
                WorldGeneration = packetWorldGeneration,
                SaveIdentity = packetSaveIdentity,
                Generation = generation
            };

            bool IsCurrent() => IsCurrentReceivedVisualPacket(captured);
            if (!IsCurrent())
                return false;

            if (receivedVisualSource != senderID ||
                receivedVisualSourceWasCutscene != cutsceneOwnedPacket ||
                receivedVisualSourceWasNpc != npcOwnedPacket)
            {
                // PrepareReceivedCacheOwnership has already detached any old
                // cache/cursors before callback-capable retirement. Publish this
                // packet's local lane before the remaining native release so a
                // same-lane reentrant packet cannot repeat the old transition.
                targetStates.Clear();
                retiredNativeTargetIds.Clear();
                receivedVisualSource = senderID;
                receivedVisualSourceWasCutscene = cutsceneOwnedPacket;
                receivedVisualSourceWasNpc = npcOwnedPacket;
                receivedPuppetEpoch = 0U;
                lastEpochSequence = 0U;
                hasEpochSequence = false;
                ReleaseNetworkPuppets(
                    "authoritative NPC visual source changed",
                    clearReceivedEpoch: true,
                    isCurrentPacket: IsCurrent);
                if (!IsCurrent())
                    return false;
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} NPC visual authority changed to " +
                    $"{SteamFriends.GetFriendPersonaName(senderID)}");
            }

            if (!hasEpochSequence || IsSequenceNewer(sequence, lastEpochSequence))
            {
                bool epochChanged = receivedPuppetEpoch != puppetEpoch;
                uint previousEpoch = receivedPuppetEpoch;
                remoteEpochEnded = previousEpoch != 0U && puppetEpoch == 0U;
                hasEpochSequence = true;
                lastEpochSequence = sequence;
                if (epochChanged)
                {
                    if (previousEpoch != 0U)
                    {
                        ReleaseNetworkPuppets(
                            puppetEpoch == 0U
                                ? "authoritative cutscene epoch ended"
                                : $"authoritative epoch changed to {puppetEpoch}",
                            clearReceivedEpoch: true,
                            isCurrentPacket: IsCurrent);
                        // ReleaseNetworkPuppets can re-enter synchronization.
                        // The original packet may publish its epoch only while
                        // its exact source and packet generation still own the
                        // receive lane after those native callbacks.
                        if (!IsCurrent() || !hasEpochSequence ||
                            lastEpochSequence != sequence)
                        {
                            remoteEpochEnded = false;
                            return false;
                        }
                    }

                    receivedPuppetEpoch = puppetEpoch;
                    retiredNativeTargetIds.Clear();
                    if (IsHost)
                        targetStates.Clear();
                    if (puppetEpoch != 0U)
                    {
                        CoopMod.Logger.LogInfo(
                            $"{LogPrefix} Received cutscene motion epoch {puppetEpoch}");
                    }
                }
            }
            else if (puppetEpoch != receivedPuppetEpoch)
            {
                // An older header may still carry newer per-target entries in
                // the same epoch, but a delayed packet from a retired epoch
                // cannot reinstall targets, including an unseen NPC ID.
                remoteEpochEnded = false;
                return false;
            }

            if (!IsCurrent())
            {
                remoteEpochEnded = false;
                return false;
            }

            packetAdmission = captured;
            return true;
        }

        private void ReleaseNetworkPuppets(
            string reason,
            bool clearReceivedEpoch = true,
            Func<bool> isCurrentPacket = null)
        {
            bool IsCurrent() => isCurrentPacket == null || isCurrentPacket();
            int released = 0;
            foreach (TargetState state in targetStates.Values)
            {
                if (!IsCurrent())
                    return;
                if (state == null || state.PuppetEpoch == 0U)
                    continue;

                if (!EnsureCurrentNativeTarget(state, state.Wgo))
                {
                    NpcVisualNativeTargetPolicy.Retire(
                        retiredNativeTargetIds,
                        state.NativeIdentity.UniqueId,
                        state.NativeIdentity);
                    state.PuppetEpoch = 0U;
                    continue;
                }

                // The host may have committed a newer canonical placement.
                // This normal epoch release preserves its existing behavior;
                // cache handoff detaches targetStates before reaching this leaf.
                if (!IsHost && state.Wgo != null &&
                    state.PositionSamples.Count > 0 &&
                    !IsLocallyPresentedActor(state.Wgo))
                {
                    PositionSample latest =
                        state.PositionSamples[state.PositionSamples.Count - 1];
                    ApplyNetworkPosition(
                        state.Wgo,
                        ref state.NativeIdentity,
                        latest.Position,
                        ownsMovement: false,
                        chunk: state.Chunk);
                    if (!IsCurrent())
                        return;
                }

                state.PuppetEpoch = 0U;
                if (!EnsureCurrentNativeTarget(state, state.Wgo))
                {
                    NpcVisualNativeTargetPolicy.Retire(
                        retiredNativeTargetIds,
                        state.NativeIdentity.UniqueId,
                        state.NativeIdentity);
                    continue;
                }
                RestoreLocalDepthSorting(state);
                released++;
                if (!IsCurrent())
                    return;
            }

            // RestoreLocalDepthSorting and ApplyNetworkPosition can re-enter
            // the receiver. A successor's nonzero epoch belongs to its packet.
            if (clearReceivedEpoch && IsCurrent())
                receivedPuppetEpoch = 0U;
            if (released > 0 && IsCurrent())
            {
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Released {released} cutscene NPC puppet(s) ({reason})");
            }
        }

        private bool IsCurrentReceivedVisualPacket(object packetAdmission)
        {
            ReceivedPacketAdmission captured =
                packetAdmission as ReceivedPacketAdmission;
            return captured != null &&
                captured.Generation == receivedCachePacketGeneration &&
                IsCurrentReceivedVisualSource(
                    captured.Sender,
                    captured.NpcOwned,
                    captured.CutsceneOwned,
                    captured.Owner,
                    captured.Transition,
                    captured.WorldNamespace,
                    captured.WorldGeneration,
                    captured.SaveIdentity);
        }

        private bool PrepareReceivedCacheOwnership(
            CSteamID senderID,
            out object packetWorldNamespace,
            out ulong packetWorldGeneration,
            out object packetSaveIdentity,
            out bool packetCutsceneAuthorized)
        {
            packetWorldNamespace = null;
            packetWorldGeneration = 0UL;
            packetSaveIdentity = null;
            packetCutsceneAuthorized = false;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (senderID == CSteamID.Nil || transport == null ||
                !transport.TryGetActiveWorldGenerationNamespace(
                    out packetWorldNamespace,
                    out packetWorldGeneration) ||
                packetWorldNamespace == null || packetWorldGeneration == 0UL ||
                MainGame.me?.save == null)
            {
                return false;
            }
            packetSaveIdentity = MainGame.me.save;
            object capturedWorldNamespace = packetWorldNamespace;
            ulong capturedWorldGeneration = packetWorldGeneration;
            object capturedSaveIdentity = packetSaveIdentity;

            bool cutsceneOwnsPacket =
                Patches.CutsceneSyncPatches.IsRemoteNpcVisualAuthority(senderID);
            object selectedNpcIdentity = null;
            bool npcOwnsPacketAtEntry = !cutsceneOwnsPacket &&
                Patches.NpcInteractionSyncPatches
                    .TryGetNpcVisualPresentationIdentity(
                        senderID,
                        out selectedNpcIdentity);
            NpcVisualCacheOwnerReceipt candidate = npcOwnsPacketAtEntry
                ? new NpcVisualCacheOwnerReceipt(
                    senderID.m_SteamID,
                    selectedNpcIdentity,
                    packetWorldNamespace,
                    packetWorldGeneration,
                    packetSaveIdentity)
                : null;

            bool IsNpcCandidateCurrent() =>
                IsCurrentNpcVisualSelection(senderID, selectedNpcIdentity) &&
                IsSamePacketWorld(
                    transport,
                    capturedWorldNamespace,
                    capturedWorldGeneration,
                    capturedSaveIdentity);

            bool IsNonNpcPacketCurrent()
            {
                if (cutsceneOwnsPacket)
                {
                    return Patches.CutsceneSyncPatches
                            .IsRemoteNpcVisualAuthority(senderID) &&
                        IsSamePacketWorld(
                            transport,
                            capturedWorldNamespace,
                            capturedWorldGeneration,
                            capturedSaveIdentity);
                }

                // A host/cutscene packet that began before retirement may not
                // overwrite a reentrant NPC successor, including one with the
                // same sender and a replacement presentation identity.
                bool stillCutscene = Patches.CutsceneSyncPatches
                    .IsRemoteNpcVisualAuthority(senderID);
                bool npcSuccessor = Patches.NpcInteractionSyncPatches
                    .TryGetNpcVisualPresentationIdentity(
                        senderID,
                        out object _);
                return !stillCutscene && !npcSuccessor && !IsHost &&
                    senderID ==
                        (SteamLobbyManager.Instance?.GetLobbyOwner() ??
                         CSteamID.Nil) &&
                    IsSamePacketWorld(
                        transport,
                        capturedWorldNamespace,
                        capturedWorldGeneration,
                        capturedSaveIdentity);
            }

            bool hasUnownedCache = targetStates.Count != 0 ||
                receivedVisualSource != CSteamID.Nil;
            bool prepared = receivedCacheOwnership.TryPrepareReceive(
                cutsceneOwnsPacket,
                senderID.m_SteamID,
                candidate,
                packetWorldNamespace,
                packetWorldGeneration,
                packetSaveIdentity,
                hasUnownedCache,
                npcOwnsPacketAtEntry ? (Func<bool>)IsNpcCandidateCurrent : null,
                IsNonNpcPacketCurrent,
                retirement => CompleteNpcVisualCacheRetirement(
                    DetachReceivedCache(retirement),
                    cutsceneOwnsPacket
                        ? "cutscene visual source took ownership"
                        : npcOwnsPacketAtEntry
                            ? "selected NPC visual owner changed"
                            : "host visual source took ownership"),
                out NpcVisualCacheOwnerReceipt _,
                out object _,
                out bool _);
            if (!prepared ||
                !IsSamePacketWorld(
                    transport,
                    packetWorldNamespace,
                    packetWorldGeneration,
                    packetSaveIdentity))
            {
                return false;
            }

            packetCutsceneAuthorized = cutsceneOwnsPacket;
            return true;
        }

        internal bool RetireNpcVisualCache(
            ulong senderSteamId,
            object presentationIdentity,
            string reason)
        {
            object work = DetachNpcVisualCache(
                    senderSteamId,
                    presentationIdentity);
            if (work == null)
                return false;
            CompleteNpcVisualCacheRetirement(work, reason);
            return true;
        }

        internal object DetachNpcVisualCache(
            ulong senderSteamId,
            object presentationIdentity)
        {
            return receivedCacheOwnership.TryDetach(
                    senderSteamId,
                    presentationIdentity,
                    out NpcVisualCacheRetirement retirement)
                ? DetachReceivedCache(retirement)
                : null;
        }

        internal void InvalidateNpcVisualCacheRetirements()
        {
            receivedCacheOwnership.InvalidateRetirements();
        }

        internal void CompleteNpcVisualCacheRetirement(
            object work,
            string reason)
        {
            DetachedReceivedCacheWork detached =
                work as DetachedReceivedCacheWork;
            if (detached == null)
                return;

            for (int i = 0; i < detached.States.Count; i++)
            {
                TargetState state = detached.States[i];
                if (state?.PuppetEpoch == 0U || state.Wgo == null)
                    continue;

                RestoreDetachedCacheDepth(
                    state,
                    detached.Retirement,
                    detached.Game,
                    detached.Save,
                    detached.Registry);
            }

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Retired received NPC cache ({reason})");
        }

        private object DetachReceivedCache(
            NpcVisualCacheRetirement retirement,
            string reason = null)
        {
            var detached = new List<TargetState>(targetStates.Count);
            foreach (TargetState state in targetStates.Values)
                detached.Add(state);

            // Detach every cache and cursor before any native cleanup can call
            // back into synchronization or install a successor receipt.
            targetStates.Clear();
            retiredNativeTargetIds.Clear();
            receivedVisualSource = CSteamID.Nil;
            receivedVisualSourceWasCutscene = false;
            receivedVisualSourceWasNpc = false;
            receivedPuppetEpoch = 0U;
            lastEpochSequence = 0U;
            hasEpochSequence = false;

            return new DetachedReceivedCacheWork
            {
                Retirement = retirement,
                States = detached,
                Game = MainGame.me,
                Save = MainGame.me?.save,
                Registry = WGORegistry.Instance
            };
        }

        private void RestoreDetachedCacheDepth(
            TargetState state,
            NpcVisualCacheRetirement retirement,
            MainGame capturedGame,
            object capturedSave,
            WGORegistry capturedRegistry)
        {
            WorldGameObject actor = state.Wgo;
            long uniqueId = actor.unique_id;
            bool Current()
            {
                SteamP2PManager transport = SteamP2PManager.Instance;
                if (transport == null ||
                    !ReferenceEquals(MainGame.me, capturedGame) ||
                    !ReferenceEquals(capturedGame?.save, capturedSave) ||
                    !ReferenceEquals(WGORegistry.Instance, capturedRegistry) ||
                    !EnsureCurrentNativeTarget(state, actor))
                {
                    return false;
                }

                return transport != null &&
                    transport.TryGetActiveWorldGenerationNamespace(
                        out object currentNamespace,
                        out ulong currentGeneration) &&
                    receivedCacheOwnership.IsCurrentRetirement(
                        retirement,
                        currentNamespace,
                        currentGeneration,
                        MainGame.me?.save) &&
                    ReferenceEquals(MainGame.me, capturedGame) &&
                    ReferenceEquals(capturedGame?.save, capturedSave) &&
                    ReferenceEquals(WGORegistry.Instance, capturedRegistry) &&
                    actor.unique_id == uniqueId &&
                    !IsLocallyPresentedActor(actor);
            }

            if (!Current())
                return;

            try
            {
                RoundAndSortComponent sorter = actor.round_and_sort;
                if (sorter == null || !Current())
                    return;
                sorter.SetZ();
                if (!Current())
                    return;
                sorter.MarkPositionDirty();
                if (!Current())
                    return;
                sorter.DoUpdateStuff(true);
                if (!Current())
                    return;
                actor.RefreshPositionCache();
            }
            catch
            {
                // An exact stale cache retirement is best-effort native cleanup.
            }
        }

        private bool IsCurrentNpcVisualSelection(
            CSteamID senderID,
            object presentationIdentity)
        {
            return presentationIdentity != null &&
                Patches.CutsceneSyncPatches.IsRemoteNpcVisualAuthority(senderID) == false &&
                Patches.NpcInteractionSyncPatches
                    .TryGetNpcVisualPresentationIdentity(
                        senderID,
                        out object currentIdentity) &&
                ReferenceEquals(currentIdentity, presentationIdentity);
        }

        internal bool IsCurrentReceivedVisualSource(
            CSteamID senderID,
            bool npcOwnedPacket,
            bool cutsceneOwnedPacket,
            NpcVisualCacheOwnerReceipt expectedOwner,
            object expectedTransition,
            object expectedWorldNamespace,
            ulong expectedWorldGeneration,
            object expectedSaveIdentity)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (!IsSamePacketWorld(
                    transport,
                    expectedWorldNamespace,
                    expectedWorldGeneration,
                    expectedSaveIdentity))
            {
                return false;
            }

            if (npcOwnedPacket)
            {
                NpcVisualCacheOwnerReceipt current =
                    receivedCacheOwnership.Current;
                return current != null &&
                    ReferenceEquals(current, expectedOwner) &&
                    receivedCacheOwnership.IsCurrent(expectedOwner) &&
                    ReferenceEquals(
                        receivedCacheOwnership.Transition,
                        expectedTransition) &&
                    current.SenderSteamId == senderID.m_SteamID &&
                    ReferenceEquals(
                        current.WorldNamespace,
                        expectedWorldNamespace) &&
                    current.WorldGeneration == expectedWorldGeneration &&
                    ReferenceEquals(
                        current.SaveIdentity,
                        expectedSaveIdentity) &&
                    IsCurrentNpcVisualSelection(
                        senderID,
                        current.PresentationIdentity) &&
                    ReferenceEquals(
                        receivedCacheOwnership.Current,
                        expectedOwner) &&
                    ReferenceEquals(
                        receivedCacheOwnership.Transition,
                        expectedTransition) &&
                    IsSamePacketWorld(
                        transport,
                        expectedWorldNamespace,
                        expectedWorldGeneration,
                        expectedSaveIdentity);
            }

            if (!receivedCacheOwnership.IsCurrentUnownedTransition(
                    expectedTransition))
            {
                return false;
            }

            if (cutsceneOwnedPacket)
            {
                return Patches.CutsceneSyncPatches
                        .IsRemoteNpcVisualAuthority(senderID) &&
                    receivedCacheOwnership.IsCurrentNonNpcSource(
                        senderID.m_SteamID,
                        cutsceneOwned: true,
                        expectedTransition,
                        expectedWorldNamespace,
                        expectedWorldGeneration,
                        expectedSaveIdentity) &&
                    IsSamePacketWorld(
                        transport,
                        expectedWorldNamespace,
                        expectedWorldGeneration,
                        expectedSaveIdentity);
            }

            bool stillCutscene = Patches.CutsceneSyncPatches
                .IsRemoteNpcVisualAuthority(senderID);
            bool npcSuccessor = Patches.NpcInteractionSyncPatches
                .TryGetNpcVisualPresentationIdentity(
                    senderID,
                    out object _);
            return !stillCutscene && !npcSuccessor &&
                !IsHost &&
                senderID ==
                    (SteamLobbyManager.Instance?.GetLobbyOwner() ??
                     CSteamID.Nil) &&
                receivedCacheOwnership.IsCurrentNonNpcSource(
                    senderID.m_SteamID,
                    cutsceneOwned: false,
                    expectedTransition,
                    expectedWorldNamespace,
                    expectedWorldGeneration,
                    expectedSaveIdentity) &&
                IsSamePacketWorld(
                    transport,
                    expectedWorldNamespace,
                    expectedWorldGeneration,
                    expectedSaveIdentity);
        }

        private static bool IsSamePacketWorld(
            SteamP2PManager transport,
            object expectedWorldNamespace,
            ulong expectedWorldGeneration,
            object expectedSaveIdentity)
        {
            return transport != null && expectedWorldNamespace != null &&
                expectedWorldGeneration != 0UL &&
                expectedSaveIdentity != null &&
                transport.TryGetActiveWorldGenerationNamespace(
                    out object currentNamespace,
                    out ulong currentGeneration) &&
                ReferenceEquals(currentNamespace, expectedWorldNamespace) &&
                currentGeneration == expectedWorldGeneration &&
                ReferenceEquals(
                    MainGame.me?.save,
                    expectedSaveIdentity);
        }

        private static bool SameCacheOwner(
            NpcVisualCacheOwnerReceipt left,
            NpcVisualCacheOwnerReceipt right)
        {
            return left != null && right != null &&
                left.SenderSteamId == right.SenderSteamId &&
                ReferenceEquals(left.PresentationIdentity,
                    right.PresentationIdentity) &&
                ReferenceEquals(left.WorldNamespace, right.WorldNamespace) &&
                left.WorldGeneration == right.WorldGeneration &&
                ReferenceEquals(left.SaveIdentity, right.SaveIdentity);
        }

        private void ResetReceivedCacheOwnership()
        {
            receivedCacheOwnership.Reset();
            unchecked
            {
                receivedCachePacketGeneration++;
            }
        }
    }
}
