using System;
using System.Collections.Generic;
using System.IO;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Decisions 107 and 109: the dismantling work on a shared timed removal, after d-hp1's pattern. A member's work is
    // its own tool and energy (DoAction on its own player, so the energy is spent locally as native does), sent to the host
    // as a delta (sub-type 32). The host sums each delta once per contributor and work sequence into the object's
    // progress and broadcasts the state and the progress (sub-type 33), with each contributor's last summed sequence. A
    // member shows the host's progress plus its own unconfirmed work. A member never completes the removal locally: its
    // work stops short of the craft's end, and the host's completion runs the native finish once.
    public partial class CombatSync
    {
        internal const byte SubDismantleDelta = 32;
        internal const byte SubDismantleState = 33;

        // A member's own sequence for its dismantling deltas, advanced only by a delta the transport accepted.
        private uint dismantleWorkSequence;
        private readonly Dictionary<long, DismantleMirror> dismantleMirrors = new Dictionary<long, DismantleMirror>();

        private sealed class DismantleMirror
        {
            internal float HostProgress;
            internal readonly List<KeyValuePair<uint, float>> Unconfirmed = new List<KeyValuePair<uint, float>>();

            internal float Total()
            {
                float total = HostProgress;
                foreach (KeyValuePair<uint, float> entry in Unconfirmed) total += entry.Value;
                return total;
            }
        }

        // ---- The member's work (the Harmony gate for BuildModeLogics.ProcessRemovingCraft) ----

        /// <summary>
        /// A member's share of a shared timed removal for this frame. The native finish is never run here: the member's
        /// work is sent as a delta and kept short of the craft's end, so the host completes it.
        /// </summary>
        internal void TryMemberDismantleWork(WorldGameObject wgo, float deltaTime)
        {
            if (IsHost || !IsSyncEnabled || !IsOnline) return;
            CraftComponent craft = wgo.components?.craft;
            CraftDefinition definition = craft?.current_craft;
            if (craft == null || !craft.is_crafting || definition == null) return;
            if (WGOStateSync.Instance == null || !WGOStateSync.Instance.TryGetIncarnation(wgo.unique_id, out uint incarnation) ||
                incarnation == 0U)
                return;

            float craftTime = definition.craft_time.EvaluateFloat(wgo, MainGame.me.player);
            float share = craftTime <= 0.001f ? 1f : deltaTime / craftTime;
            float before = wgo.progress;
            if (before + share >= 1f) return;

            wgo.progress = 0f;
            bool spent = craft.DoAction(MainGame.me.player, deltaTime, false);
            float amount = wgo.progress;
            wgo.progress = before;
            if (spent && amount > 0f) TrySendDismantleWork(wgo, incarnation, amount);
        }

        private bool TrySendDismantleWork(WorldGameObject wgo, uint incarnation, float amount)
        {
            uint workSequence = dismantleWorkSequence + 1U;
            if (workSequence == 0U) return false;
            var frame = new DismantleDeltaFrame
            {
                Uid = wgo.unique_id,
                Incarnation = incarnation,
                WorkSequence = workSequence,
                Amount = amount,
            };
            if (!RemovalWorkFrameCodec.TryEncodeDelta(frame, out byte[] body)) return false;
            object operation = CaptureSyncSequenceOperation();
            if (operation == null || !TryReserveNextSequence(operation, out uint sequence)) return false;
            byte[] payload = CombatPayload(SubDismantleDelta, sequence, body);
            bool accepted = SteamP2PManager.Instance != null &&
                SteamP2PManager.Instance.SendCombatSyncToHost(payload, () => IsSyncSequenceOperationCurrent(operation));
            if (!accepted) return false;

            dismantleWorkSequence = workSequence;
            DismantleMirror mirror = MirrorFor(wgo.unique_id);
            mirror.Unconfirmed.Add(new KeyValuePair<uint, float>(workSequence, amount));
            wgo.progress = mirror.Total();
            return true;
        }

        // ---- The host (sub-type 32 and the state broadcast) ----

        /// <summary>The host sums a member's delta once; a completed removal is finished by the host's native craft finish.</summary>
        internal void HandleDismantleDelta(BinaryReader reader, CSteamID senderID)
        {
            if (!IsHost || !CheckSequence(reader, senderID)) return;
            byte[] body = ReadRemaining(reader);
            if (!RemovalWorkFrameCodec.TryDecodeDelta(body, out DismantleDeltaFrame frame)) return;
            SpawnSync sync = SpawnSync.Instance;
            if (sync == null || !sync.TryAdmitDismantleDelta(frame.Uid, frame.Incarnation, senderID.m_SteamID,
                    IsLobbyPresent(senderID.m_SteamID), frame.WorkSequence, frame.Amount, out WorldGameObject target))
                return;

            float amount = frame.Amount;
            ApplyRemoteState(() => { target.progress += amount; });
            if (target.progress >= 1f)
            {
                sync.FinishDismantleOnHost(target);
                return;
            }
            BroadcastDismantleState(target, RemovalWorkFrameCodec.StateDismantling);
        }

        /// <summary>The host's state of one removal (start, progress or cancel) to every peer, with the contributors' sequences.</summary>
        internal void BroadcastDismantleState(WorldGameObject target, byte state)
        {
            if (!IsHost || !IsOnline || target == null) return;
            SpawnSync sync = SpawnSync.Instance;
            if (sync == null || WGOStateSync.Instance == null) return;
            if (!WGOStateSync.Instance.TryGetIncarnation(target.unique_id, out uint incarnation) || incarnation == 0U) return;
            var frame = new DismantleStateFrame
            {
                Uid = target.unique_id,
                Incarnation = incarnation,
                State = state,
                Progress = target.progress,
                Contributors = sync.DismantleContributors(target.unique_id),
            };
            if (!RemovalWorkFrameCodec.TryEncodeState(frame, out byte[] body)) return;
            object operation = CaptureSyncSequenceOperation();
            if (operation == null || !TryReserveNextSequence(operation, out uint sequence)) return;
            SteamP2PManager.Instance?.BroadcastCombatSync(CombatPayload(SubDismantleState, sequence, body),
                () => IsSyncSequenceOperationCurrent(operation));
        }

        // The host re-sends the progress of its running removals at the flush cadence, so its own work and the summed
        // work reach the members between their deltas.
        private void BroadcastActiveDismantles()
        {
            SpawnSync sync = SpawnSync.Instance;
            if (sync == null || !IsOnline) return;
            foreach (long uid in sync.DismantleActiveUids())
            {
                WorldGameObject target = FindWgoByUniqueId(uid);
                if (target == null || target.is_removed || !target.is_removing) continue;
                BroadcastDismantleState(target, RemovalWorkFrameCodec.StateDismantling);
            }
        }

        // ---- The member's mirror (sub-type 33) ----

        /// <summary>
        /// The host's state on a member's copy. A start or progress mirrors the removal flag and the craft without the native
        /// start (which would drop the station's needs locally); a cancel clears the removal state on the copy without starting a queued craft (RemovalCancelRules).
        /// </summary>
        internal void HandleDismantleState(BinaryReader reader, CSteamID senderID)
        {
            if (IsHost || !CheckSequence(reader, senderID)) return;
            if (!SteamP2PManager.IsExactCurrentLobbyOwner(senderID)) return;
            byte[] body = ReadRemaining(reader);
            if (!RemovalWorkFrameCodec.TryDecodeState(body, out DismantleStateFrame frame)) return;
            WorldGameObject wgo = FindWgoByUniqueId(frame.Uid);
            if (wgo == null || wgo.is_removed || WGOStateSync.Instance == null) return;
            if (!WGOStateSync.Instance.TryGetIncarnation(frame.Uid, out uint held) || held != frame.Incarnation) return;

            ApplyRemoteState(() =>
            {
                if (frame.State == RemovalWorkFrameCodec.StateCancelled)
                {
                    MirrorCancel(wgo);
                    return;
                }
                MirrorDismantle(wgo, frame);
            });
        }

        private void MirrorDismantle(WorldGameObject wgo, DismantleStateFrame frame)
        {
            if (WGOStateSync.Instance == null || !WGOStateSync.Instance.TryGetIncarnation(frame.Uid, out uint held) || held != frame.Incarnation) return;
            CraftComponent craft = wgo.components?.craft;
            CraftDefinition definition = BuildModeLogics.GetObjectRemoveCraftDefinition(wgo.obj_id);
            if (craft == null || definition == null) return;
            if (!craft.is_crafting || craft.current_craft != definition)
            {
                craft.current_craft = definition;
                craft.is_crafting = true;
                if (craft.craft_queue == null) craft.craft_queue = new List<CraftComponent.CraftQueueItem>();
                craft.enabled = true;
            }
            wgo.is_removing = true;

            DismantleMirror mirror = MirrorFor(frame.Uid);
            mirror.HostProgress = frame.Progress;
            ulong self = LocalSteamId();
            uint acknowledged = 0U;
            if (frame.Contributors != null)
            {
                foreach (RemovalContributor contributor in frame.Contributors)
                    if (contributor.SteamId == self) acknowledged = contributor.LastSequence;
            }
            mirror.Unconfirmed.RemoveAll(entry => entry.Key <= acknowledged);
            wgo.progress = mirror.Total();
        }

        private void MirrorCancel(WorldGameObject wgo)
        {
            CraftComponent craft = wgo.components?.craft;
            CraftDefinition definition = BuildModeLogics.GetObjectRemoveCraftDefinition(wgo.obj_id);
            // The member's copy clears the removal state only. The native cancel would end the craft and could start a
            // queued station craft here, outside the host's craft lease. The host's own cancel keeps the native path, so
            // its queued craft starts on the host (RemovalCancelRules).
            if (craft != null && craft.is_crafting && definition != null && craft.current_craft == definition)
            {
                craft.is_crafting = false;
                craft.current_craft = null;
            }
            wgo.is_removing = false;
            wgo.progress = 0f;
            dismantleMirrors.Remove(wgo.unique_id);
        }

        private DismantleMirror MirrorFor(long uniqueId)
        {
            if (!dismantleMirrors.TryGetValue(uniqueId, out DismantleMirror mirror))
            {
                mirror = new DismantleMirror();
                dismantleMirrors[uniqueId] = mirror;
            }
            return mirror;
        }
    }
}
