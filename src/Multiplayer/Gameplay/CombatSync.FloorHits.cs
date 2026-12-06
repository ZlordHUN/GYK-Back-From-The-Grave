using System;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// An occupant's hit on a mirror of a holder's floor mob (decision 101, slice d-floor2b5). The occupant's
    /// native write on the mirror is turned into a claim (sub-type 21, to the host). The host relays it to the
    /// floor's holder (22), which judges it on its own native mob through its arbitration model, applies the
    /// damage natively and, when it is lethal, runs the native death through the granted run. The holder's
    /// verdict goes to the host (23), and the host returns it to the sender only (24). HP and alive state reach
    /// every occupant through the live snapshot. A mirror is never damaged or killed locally. Rules:
    /// DungeonFloorHit.cs. Frames: FloorHitFrameCodec.cs.
    /// </summary>
    public partial class CombatSync
    {
        internal const byte SubFloorHitIntent = 21;
        internal const byte SubFloorHitRelay = 22;
        internal const byte SubFloorHitVerdict = 23;
        internal const byte SubFloorHitAnswer = 24;

        // Occupant: the operation counter of its own intents. The holder's model refuses a repeated operation.
        private ulong nextFloorHitOperation;

        private ulong NextFloorHitOperation()
        {
            nextFloorHitOperation = nextFloorHitOperation == ulong.MaxValue ? 1UL : nextFloorHitOperation + 1UL;
            return nextFloorHitOperation;
        }

        /// <summary>
        /// Sends an occupant's claim for one hit on a mirror. Only an occupant of the floor sends. The host routes
        /// its own claims directly, since it is never a member of itself.
        /// </summary>
        internal void SendFloorHitIntent(int level, int spawnerX, int spawnerY, int slot, string objId, float claim)
        {
            if (!IsSyncEnabled || !IsOnline || !TryGetSharedSessionEpoch(out ulong epoch))
                return;
            DungeonEntrySync entry = DungeonEntrySync.Instance;
            if (entry == null || !entry.TryGetFloorRole(level, out DungeonFloorRole role, out _) ||
                role != DungeonFloorRole.Occupant)
                return;

            var frame = new FloorHitIntentFrame
            {
                Incarnation = epoch,
                Attacker = 0UL,
                OperationId = NextFloorHitOperation(),
                Level = level,
                SpawnerX = spawnerX,
                SpawnerY = spawnerY,
                Slot = slot,
                ObjId = objId,
                DamageClaim = claim
            };
            if (IsHost)
            {
                RouteFloorIntent(LocalSteamId(), frame);
                return;
            }
            if (!FloorHitFrameCodec.TryEncodeIntent(frame, out byte[] body))
                return;
            SendSharedFrame(SubFloorHitIntent, body, toHost: true);
        }

        // The occupant's claim, from the sub-type 21 dispatch (member to host). The attacker is the authenticated sender.
        private void HandleFloorHitIntent(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            byte[] body = ReadRemaining(reader);
            if (!FloorHitFrameCodec.TryDecodeIntent(body, out FloorHitIntentFrame frame) || frame.Attacker != 0UL)
                return;
            RouteFloorIntent(senderID.m_SteamID, frame);
        }

        // The host's routing of one claim. Only an occupant of the floor reaches the holder, and the holder only from this host.
        private void RouteFloorIntent(ulong attacker, FloorHitIntentFrame frame)
        {
            if (!IsHost || !TryGetSharedSessionEpoch(out ulong epoch) || frame.Incarnation != epoch || !IsFloorHitFrameSane(frame))
                return;

            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            ulong host = LocalSteamId();
            bool occupant = ledger.IsOccupant(attacker, frame.Level) &&
                ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(attacker, epoch));
            bool hasHolder = ledger.TryGetHolder(frame.Level, host, out ulong holder);
            frame.Attacker = attacker;
            switch (DungeonFloorHitRelay.Decide(occupant, hasHolder, holder, host, attacker))
            {
                case DungeonFloorHitRelayAction.JudgeHere:
                    JudgeFloorHit(attacker, frame, fromHost: true);
                    break;
                case DungeonFloorHitRelayAction.RelayToHolder:
                    if (FloorHitFrameCodec.TryEncodeIntent(frame, out byte[] relay))
                        SendSharedFrameTo(new CSteamID(holder), SubFloorHitRelay, relay);
                    break;
            }
        }

        // The holder's intent, from the sub-type 22 dispatch (host to holder). The route admits only the lobby owner.
        private void HandleFloorHitRelay(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            byte[] body = ReadRemaining(reader);
            if (!FloorHitFrameCodec.TryDecodeIntent(body, out FloorHitIntentFrame frame) || !IsFloorHitFrameSane(frame))
                return;
            // The route admits this sub-type only from the lobby owner, so the relay is from the host.
            JudgeFloorHit(frame.Attacker, frame, fromHost: true);
        }

        // The holder judges one admitted claim on its own native mob, applies the damage, and sends the verdict.
        // A refused claim changes nothing except the verdict. Nothing is applied unless the session, the floor and
        // the attacker all check out.
        private void JudgeFloorHit(ulong attacker, FloorHitIntentFrame frame, bool fromHost)
        {
            if (!TryGetSharedSessionEpoch(out ulong epoch) || frame.Incarnation != epoch)
                return;
            ulong local = LocalSteamId();
            DungeonEntrySync entry = DungeonEntrySync.Instance;
            bool holdsLoaded = entry != null && entry.TryGetFloorRole(frame.Level, out DungeonFloorRole role, out _) &&
                role == DungeonFloorRole.Holder && DungeonFloorLiveSync.TryLoadedFloorLevel(out int loaded) && loaded == frame.Level;
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            bool occupant = ledger.IsOccupant(attacker, frame.Level) &&
                ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(attacker, epoch));
            if (!DungeonFloorHitHolderRule.Admits(fromHost, true, holdsLoaded, occupant, attacker, local))
                return;

            WorldGameObject mob = DungeonMirrorSync.FindHeldFloorMob(frame.Level, frame.SpawnerX, frame.SpawnerY, frame.Slot);
            HitResult result;
            if (mob == null || mob.is_dead || mob.obj_id != frame.ObjId)
            {
                result = new HitResult { Verdict = HitVerdict.Refused, Refusal = HitRefusal.UnknownTarget };
            }
            else
            {
                result = JudgeFloorMobHit(mob, attacker, frame.OperationId, epoch, frame.DamageClaim);
                if (result.Verdict == HitVerdict.Applied)
                {
                    if (result.Died)
                    {
                        // The killer of record for this death is the attacker (decision DX). Its drops are reserved to it.
                        RecordFloorMobKiller(mob, attacker, frame.SpawnerX, frame.SpawnerY, frame.Slot);
                        ReleaseFloorMobTarget(mob.unique_id);
                        GrantOwnMobDeath(mob);
                    }
                    else
                    {
                        mob.hp = result.Hp;
                    }
                }
            }

            var verdict = new FloorHitVerdictFrame
            {
                Incarnation = epoch,
                Attacker = attacker,
                OperationId = frame.OperationId,
                Level = frame.Level,
                SpawnerX = frame.SpawnerX,
                SpawnerY = frame.SpawnerY,
                Slot = frame.Slot,
                Hp = result.Hp,
                Verdict = result.Verdict,
                Refusal = result.Refusal,
                Died = result.Died,
                Killer = result.Died ? attacker : 0UL
            };
            if (!FloorHitFrameCodec.TryEncodeVerdict(verdict, out byte[] body))
                return;
            if (IsHost)
                RouteFloorVerdict(local, verdict);
            else
                SendSharedFrame(SubFloorHitVerdict, body, toHost: true);
        }

        // The holder's verdict, from the sub-type 23 dispatch (member to host).
        private void HandleFloorHitVerdict(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            byte[] body = ReadRemaining(reader);
            if (!FloorHitFrameCodec.TryDecodeVerdict(body, out FloorHitVerdictFrame verdict))
                return;
            RouteFloorVerdict(senderID.m_SteamID, verdict);
        }

        // The host returns a holder's verdict to the sender of the claim, and to nobody else.
        private void RouteFloorVerdict(ulong sender, FloorHitVerdictFrame verdict)
        {
            if (!IsHost || !TryGetSharedSessionEpoch(out ulong epoch) || verdict.Incarnation != epoch)
                return;
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            ulong host = LocalSteamId();
            bool fromHolder = ledger.TryGetHolder(verdict.Level, host, out ulong holder) && holder == sender;
            // The host keeps the holder's lethal verdicts: a reserved drop create must name one of their killers.
            if (fromHolder) RecordFloorVerdictKill(verdict);
            if (!DungeonFloorHitVerdictRule.ForwardToAttacker(fromHolder, verdict.Attacker, host))
                return;
            if (FloorHitFrameCodec.TryEncodeVerdict(verdict, out byte[] body))
                SendSharedFrameTo(new CSteamID(verdict.Attacker), SubFloorHitAnswer, body);
        }

        // The verdict the occupant receives, from the sub-type 24 dispatch (host to occupant). Nothing is applied
        // here: the mirror's hit points come from the holder's live snapshot.
        private void HandleFloorHitAnswer(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            byte[] body = ReadRemaining(reader);
            if (!FloorHitFrameCodec.TryDecodeVerdict(body, out FloorHitVerdictFrame verdict))
                return;
            if (!TryGetSharedSessionEpoch(out ulong epoch) || verdict.Incarnation != epoch || verdict.Attacker != LocalSteamId())
                return;
            CoopMod.Logger.LogDebug($"{LogPrefix} Floor hit {verdict.OperationId} on slot {verdict.Slot}: " +
                $"{verdict.Verdict} ({verdict.Refusal}) hp={verdict.Hp} died={verdict.Died}");
        }

        /// <summary>
        /// True when a native hit on this mob is judged here, by its holder, and needs no shared-hit window. The
        /// host keeps its own floors on the shared path, so only a member holder is affected.
        /// </summary>
        internal bool IsNativeFloorHitJudgedHere(WorldGameObject victim) =>
            !IsHost && DungeonMirrorSync.HoldsFloorMob(victim);

        private static bool IsFloorHitFrameSane(FloorHitIntentFrame frame) =>
            DungeonFloorReference.IsLevelValid(frame.Level) && frame.Slot >= 0 && frame.Slot <= DungeonFloorKeys.MaxSlot;

        // Sends one combat frame to a single peer, with this machine's own sequence, as the drop-claim answers do.
        private void SendSharedFrameTo(CSteamID peer, byte subType, byte[] body)
        {
            if (!IsSyncEnabled || !IsOnline || body == null)
                return;
            object operation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(operation, out uint sequence))
                return;

            using (var stream = new MemoryStream(body.Length + 8))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(subType);
                bw.Write(sequence);
                bw.Write(body);
                bw.Flush();
                SteamP2PManager.Instance?.SendCombatSyncToPeer(peer, stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(operation));
            }
        }
    }
}
