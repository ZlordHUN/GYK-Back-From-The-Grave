using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Shared work on an ordinary object adds up (decision 106, parts b1 and b2).
    /// A member's work is sent to the host as work deltas (sub-type 30) and is
    /// not sent as an absolute HP. The host sums each delta once per (sender,
    /// sequence) and broadcasts the object's HP and contributors (sub-type 31).
    /// Peers take a shared object's absolute HP from the host only. The member
    /// whose delta takes the host's HP to zero is the finisher; the host grants
    /// the death only to that member through the existing request and decision
    /// frames (sub-types 14 and 15). A zero applied on the host from a member's
    /// delta runs no zero-HP activity on the host.
    ///
    /// A world mob's shot is the one damage every game simulates: each game runs
    /// the mob and its projectile, and each shot lands on that game's own copy of
    /// the object. Only the host's copy is work. A member's HP write for its copy
    /// of the shot is not added to its ledger, is not queued as an absolute HP
    /// and leaves its object at the HP the host last gave it, so the host's HP
    /// (sub-type 31) is the only thing that moves it. Every other write, tool work
    /// included, is summed as before.
    /// </summary>
    public partial class CombatSync
    {
        /// <summary>Combat sub-type of a member's work delta (member to host).</summary>
        internal const byte SubSharedWorkDelta = 30;

        /// <summary>Combat sub-type of the host's HP and contributors (host to peers).</summary>
        internal const byte SubSharedWorkHp = 31;

        // Test and diagnostic reads of the shared-work state.
        internal int SharedWorkRecordCount => sharedWorkSum.TargetCount;
        internal int SharedWorkLedgerCount => sharedWorkLedgers.Count;
        internal long SharedWorkLastEvicted => sharedWorkSum.LastEvicted;

        // The same prefix CombatSync uses in its own log lines (CombatSync.cs, LogPrefix).
        private const string SharedWorkLogPrefix = "[CombatSync]";

        // Cadence of the work frames, as the work indicator and the field batches use.
        private const float SharedWorkFlushSeconds = 0.1f;

        // Most flushes one death request may run before it sends, so a long backlog cannot stall it.
        private const int MaximumFlushesBeforeRequest = 8;

        private readonly SharedWorkSumPolicy sharedWorkSum = new SharedWorkSumPolicy();
        private readonly Dictionary<long, SharedWorkMemberLedger> sharedWorkLedgers =
            new Dictionary<long, SharedWorkMemberLedger>();
        private uint nextHostWorkSequence;
        private float lastSharedWorkFlushTime;

        // The non-combat hit of one world mob's shot on a shared ordinary object, while it runs here
        // (ProjectileObject.OnHitNonCombat), and the session it began in. Only a member opens it.
        private WorldGameObject mobShotWindowTarget;
        private ulong mobShotWindowEpoch;
        private int mobShotCopiesDropped;

        // Test and diagnostic read: how many member writes were a copy of the host's shot and changed nothing.
        internal int MobShotCopiesDropped => mobShotCopiesDropped;

        /// <summary>
        /// An ordinary object whose work is shared: online, a live ordinary object
        /// (a Default object with health, not a player, mob, NPC or removed object),
        /// not a dungeon mirror, and not relayed to the host's own interaction path.
        /// </summary>
        internal bool IsSharedWorkObject(WorldGameObject wgo)
        {
            if (!IsOnline || wgo == null || wgo.is_removed || wgo.is_player || wgo.is_dead)
                return false;
            if (wgo.obj_def == null || wgo.obj_def.type != ObjectDefinition.ObjType.Default)
                return false;
            if (IsSharedMobCandidate(wgo) || DungeonMirrorMarks.IsMirror(wgo))
                return false;
            if (HostAuthorityInteractionSync.ShouldRelay(wgo))
                return false;
            HPActionComponent hp = wgo.components?.hp;
            return hp != null && hp.HasHPInDefinition();
        }

        private static SharedWorkContext SharedWorkContextOf(ulong epoch, ulong sender, bool present) =>
            new SharedWorkContext
            {
                SessionCurrent = epoch != 0UL,
                CurrentIncarnation = epoch,
                HostSteamId = LocalSteamId(),
                SenderAdmitted = sender != 0UL && present,
            };

        private SharedWorkTargetFacts SharedWorkFactsOf(WorldGameObject wgo)
        {
            if (wgo == null || wgo.is_removed)
                return new SharedWorkTargetFacts();
            return new SharedWorkTargetFacts
            {
                Exists = true,
                ObjId = wgo.obj_id,
                IsPlayer = wgo.is_player,
                IsMob = wgo.obj_def != null && wgo.obj_def.type == ObjectDefinition.ObjType.Mob,
                IsPersonal = DungeonMirrorMarks.IsMirror(wgo),
                IsOrdinary = IsSharedWorkObjectDefinition(wgo),
                IsShared = IsSharedWorkObjectDefinition(wgo) && HasSharedPartners(),
            };
        }

        // The ordinary test without the online and death checks, so a sum on a dead record reads as dead.
        private bool IsSharedWorkObjectDefinition(WorldGameObject wgo)
        {
            if (wgo == null || wgo.is_removed || wgo.is_player || wgo.obj_def == null ||
                wgo.obj_def.type != ObjectDefinition.ObjType.Default)
                return false;
            if (IsSharedMobCandidate(wgo) || DungeonMirrorMarks.IsMirror(wgo))
                return false;
            HPActionComponent hp = wgo.components?.hp;
            return hp != null && hp.HasHPInDefinition() && !HostAuthorityInteractionSync.ShouldRelay(wgo);
        }

        private SharedWorkMemberLedger LedgerFor(WorldGameObject wgo, ulong epoch)
        {
            if (sharedWorkLedgers.TryGetValue(wgo.unique_id, out SharedWorkMemberLedger ledger) &&
                ledger.Incarnation == epoch && string.Equals(ledger.ObjId, wgo.obj_id, StringComparison.Ordinal))
                return ledger;
            ledger = new SharedWorkMemberLedger(wgo.unique_id, wgo.obj_id, epoch);
            sharedWorkLedgers[wgo.unique_id] = ledger;
            return ledger;
        }

        // The host tracks an object at its live HP the first time shared work reaches it.
        private bool EnsureSharedWorkTracked(WorldGameObject wgo, ulong epoch)
        {
            if (sharedWorkSum.TryRead(wgo.unique_id, out _, out _))
                return true;
            float now = Time.realtimeSinceStartup;
            if (sharedWorkSum.Track(wgo.unique_id, wgo.obj_id, epoch, wgo.hp, now))
            {
                if (sharedWorkSum.LastEvicted >= 0L)
                    CoopMod.Logger.LogInfo($"{SharedWorkLogPrefix} Released idle shared record uid={sharedWorkSum.LastEvicted} " +
                        $"for the bound (tracking uid={wgo.unique_id})");
                return true;
            }
            CoopMod.Logger.LogWarning($"{SharedWorkLogPrefix} Refused shared work on uid={wgo.unique_id}: all " +
                $"{SharedWorkSumPolicy.MaximumTargets} shared records are active");
            return false;
        }

        // ---- The write (CombatSyncPatches.HpSet_Prefix) ----

        /// <summary>
        /// The HP setter's decision for a shared ordinary object. True when the write
        /// is handled here and must not be queued as an absolute HP: a member's
        /// work is recorded for its next delta, and the host's work is summed. A
        /// member's copy of a world mob's shot is dropped (the host's copy is the work).
        /// </summary>
        internal bool TryTakeSharedWorkWrite(WorldGameObject wgo, ref float value)
        {
            if (!IsSharedWorkObject(wgo) || !TryGetSharedSessionEpoch(out ulong epoch))
                return false;
            if (IsHost)
                return HostTakesWorkWrite(wgo, epoch, ref value);

            // The window covers one write on its object; any write on it spends the window.
            bool inMobShotWindow = TakeMobShotWindow(wgo, epoch);
            float delta = wgo.hp - value;
            if (delta > 0f && inMobShotWindow)
            {
                // The member's copy of a world mob's shot is not work: the host's copy is. Its own object stays
                // at the HP the host gave it, so a host copy that lands before or after this one cannot leave
                // the two apart, and no local zero is reached that the host has not summed.
                mobShotCopiesDropped++;
                value = wgo.hp;
                return true;
            }
            if (delta > 0f)
                LedgerFor(wgo, epoch).AddWork(delta, Time.realtimeSinceStartup);
            // The member's own copy keeps the value it wrote: the host's HP and
            // the member's unconfirmed work reach it through sub-type 31.
            return true;
        }

        // ---- A world mob's shot on a shared object ----

        // A shot a world mob fired in this online session. The creation hook saw a mob as its father, and no
        // held floor enemy recorded it: only a floor's holder runs its enemies, so that shot has no second copy.
        private static bool IsWorldMobShot(ProjectileObject projectile)
        {
            return projectile != null &&
                mobProjectileAuthority.TryGetValue(projectile, out MobProjectileAuthority authority) &&
                authority.OnlineAtBirth &&
                !floorEnemyShots.TryGetValue(projectile, out _);
        }

        /// <summary>
        /// Opens the window of one non-combat hit of a world mob's shot, from the prefix of
        /// <c>ProjectileObject.OnHitNonCombat</c>. Only a member opens it, and only for a shared
        /// ordinary object. The hit's one HP write on that object, in this session, is then the
        /// member's copy of a shot the host also simulates, not work.
        /// </summary>
        internal void BeginMobShotOnSharedObject(ProjectileObject projectile, WorldGameObject target)
        {
            mobShotWindowTarget = null;
            if (IsHost || !IsSharedWorkObject(target) || !IsWorldMobShot(projectile) ||
                !TryGetSharedSessionEpoch(out ulong epoch))
                return;
            mobShotWindowTarget = target;
            mobShotWindowEpoch = epoch;
        }

        /// <summary>Closes the window that <see cref="BeginMobShotOnSharedObject"/> opened, from the finalizer.</summary>
        internal void EndMobShotOnSharedObject()
        {
            mobShotWindowTarget = null;
        }

        // The write on the window's object takes the window once. A window from another session is spent
        // and not honoured: the write is judged as work, as before.
        private bool TakeMobShotWindow(WorldGameObject wgo, ulong epoch)
        {
            if (!ReferenceEquals(mobShotWindowTarget, wgo))
                return false;
            mobShotWindowTarget = null;
            return mobShotWindowEpoch == epoch;
        }

        private bool HostTakesWorkWrite(WorldGameObject wgo, ulong epoch, ref float value)
        {
            if (!HasSharedPartners() || !EnsureSharedWorkTracked(wgo, epoch))
                return false;

            float delta = wgo.hp - value;
            if (!(delta > 0f))
            {
                // A host write that is not work sets the canonical HP.
                sharedWorkSum.SetHp(wgo.unique_id, value, Time.realtimeSinceStartup);
                return true;
            }

            float amount = delta > SharedWorkFrameCodec.MaximumAmount
                ? SharedWorkFrameCodec.MaximumAmount
                : delta;
            if (nextHostWorkSequence == uint.MaxValue)
                return true;
            nextHostWorkSequence++;
            var frame = new SharedWorkDeltaFrame
            {
                Incarnation = epoch,
                Sequence = nextHostWorkSequence,
                TargetUniqueId = wgo.unique_id,
                TargetObjId = wgo.obj_id,
                Amount = amount,
            };
            SharedWorkResult result = sharedWorkSum.Apply(frame, LocalSteamId(),
                SharedWorkContextOf(epoch, LocalSteamId(), true), SharedWorkFactsOf(wgo), Time.realtimeSinceStartup);
            if (result.Summed)
            {
                value = result.HpAfter;
            }
            else if (sharedWorkSum.TryRead(wgo.unique_id, out float hp, out _))
            {
                value = hp;
            }
            return true;
        }

        // ---- Sending (member deltas, host HP) ----

        // A member's delta to the host, on the reliable combat path. True only when the transport accepted it.
        private bool SendSharedWorkDelta(SharedWorkDeltaFrame delta)
        {
            if (!IsSyncEnabled || !IsOnline || IsHost)
                return false;
            if (!SharedWorkFrameCodec.TryEncodeDelta(delta, out byte[] body))
                return false;
            object operation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(operation, out uint sequence))
                return false;
            byte[] payload = CombatPayload(SubSharedWorkDelta, sequence, body);
            return SteamP2PManager.Instance != null &&
                SteamP2PManager.Instance.SendCombatSyncToHost(payload,
                    () => IsSyncSequenceOperationCurrent(operation));
        }

        private static byte[] CombatPayload(byte subType, uint sequence, byte[] body)
        {
            using (var stream = new MemoryStream(body.Length + 8))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(subType);
                bw.Write(sequence);
                bw.Write(body);
                bw.Flush();
                return stream.ToArray();
            }
        }

        // Each member's pending work goes out at the flush cadence; a refused send keeps it.
        private void FlushSharedWorkDeltas()
        {
            foreach (SharedWorkMemberLedger ledger in sharedWorkLedgers.Values)
            {
                if (ledger.Pending > 0f)
                    ledger.TryFlush(SendSharedWorkDelta);
            }
        }

        // The host's HP and contributors for every object whose HP changed, to all peers.
        private void BroadcastSharedWorkHp()
        {
            if (!IsHost || !IsOnline)
                return;
            var dirty = new List<long>();
            sharedWorkSum.DirtyUids(dirty);
            if (dirty.Count == 0)
                return;
            object operation = CaptureSyncSequenceOperation();
            if (operation == null)
                return;
            foreach (long uid in dirty)
            {
                if (!sharedWorkSum.TryReadRecord(uid, out string objId, out float hp, out _) ||
                    !TryGetSharedSessionEpoch(out ulong epoch))
                    continue;
                var frame = new SharedWorkHpFrame
                {
                    Incarnation = epoch,
                    TargetUniqueId = uid,
                    TargetObjId = objId,
                    Hp = hp,
                    Contributors = sharedWorkSum.ContributorsOf(uid),
                };
                if (!SharedWorkFrameCodec.TryEncodeHp(frame, out byte[] body) ||
                    !TryReserveNextSequence(operation, out uint sequence))
                    continue;
                bool accepted = SteamP2PManager.Instance != null &&
                    SteamP2PManager.Instance.BroadcastCombatSync(CombatPayload(SubSharedWorkHp, sequence, body),
                        () => IsSyncSequenceOperationCurrent(operation));
                if (accepted)
                    sharedWorkSum.MarkBroadcast(uid);
            }
        }

        /// <summary>Runs the shared-work flushes and releases at the flush cadence. Called from the update tick.</summary>
        internal void TickSharedWork(float now)
        {
            if (now - lastSharedWorkFlushTime < SharedWorkFlushSeconds)
                return;
            lastSharedWorkFlushTime = now;
            ReleaseSharedWorkStale(now);
            if (IsHost)
                BroadcastSharedWorkHp();
            else
                FlushSharedWorkDeltas();
        }

        // A host record, or a member ledger, is released when its object is destroyed or replaced (the object is
        // removed or no longer has its id), or after the idle bound. An object that is simply not in this game's
        // world (a zone not loaded) is left to the idle bound.
        private void ReleaseSharedWorkStale(float now)
        {
            if (IsHost)
            {
                var uids = new List<long>();
                sharedWorkSum.Uids(uids);
                foreach (long uid in uids)
                {
                    if (!sharedWorkSum.TryReadRecord(uid, out string objId, out _, out _))
                        continue;
                    WorldGameObject wgo = FindWgoByUniqueId(uid);
                    if (wgo != null && (wgo.is_removed || !string.Equals(wgo.obj_id, objId, StringComparison.Ordinal)) &&
                        sharedWorkSum.Release(uid))
                        CoopMod.Logger.LogInfo($"{SharedWorkLogPrefix} Released shared record uid={uid}: its object was destroyed or replaced");
                }
                var idle = new List<long>();
                sharedWorkSum.ReleaseIdle(now, idle);
                foreach (long uid in idle)
                    CoopMod.Logger.LogInfo($"{SharedWorkLogPrefix} Released shared record uid={uid} after " +
                        $"{SharedWorkSumPolicy.IdleReleaseSeconds} s with no work and nothing to broadcast");
            }

            foreach (long uid in new List<long>(sharedWorkLedgers.Keys))
            {
                SharedWorkMemberLedger ledger = sharedWorkLedgers[uid];
                WorldGameObject wgo = FindWgoByUniqueId(uid);
                if (wgo != null && (wgo.is_removed || !string.Equals(wgo.obj_id, ledger.ObjId, StringComparison.Ordinal)))
                {
                    sharedWorkLedgers.Remove(uid);
                    CoopMod.Logger.LogInfo($"{SharedWorkLogPrefix} Released member ledger uid={uid}: its object was destroyed or replaced");
                }
                else if (ledger.IsIdle(now, SharedWorkSumPolicy.IdleReleaseSeconds))
                {
                    sharedWorkLedgers.Remove(uid);
                    CoopMod.Logger.LogInfo($"{SharedWorkLogPrefix} Released member ledger uid={uid} after " +
                        $"{SharedWorkSumPolicy.IdleReleaseSeconds} s with no work and nothing unconfirmed");
                }
            }
        }

        // The death of a host-tracked object settled (its admitted death frame arrived): the record is released.
        internal void ReleaseSharedWorkForDeath(long uniqueId, string objId)
        {
            if (!IsHost)
                return;
            if (sharedWorkSum.TryReadRecord(uniqueId, out string recordObjId, out _, out bool dead) && dead &&
                string.Equals(recordObjId, objId, StringComparison.Ordinal) && sharedWorkSum.Release(uniqueId))
                CoopMod.Logger.LogInfo($"{SharedWorkLogPrefix} Released shared record uid={uniqueId}: its death settled");
        }

        // Before a member's death request for a shared object: its pending work goes first, so the host has summed
        // it before the request arrives. False when the work could not be sent; the request then waits for the next claim.
        internal bool FlushSharedWorkBeforeRequest(long uniqueId)
        {
            if (!sharedWorkLedgers.TryGetValue(uniqueId, out SharedWorkMemberLedger ledger))
                return true;
            for (int i = 0; i < MaximumFlushesBeforeRequest && ledger.Pending > 0f; i++)
            {
                if (!ledger.TryFlush(SendSharedWorkDelta))
                    return false;
            }
            return ledger.Pending <= 0f;
        }

        // ---- Receiving ----

        // A member's delta, from the sub-type 30 dispatch. Only the host sums it; every other peer ignores it.
        internal void HandleSharedWorkDelta(BinaryReader reader, CSteamID senderID)
        {
            if (!IsHost || !CheckSequence(reader, senderID))
                return;
            if (!TryGetSharedSessionEpoch(out ulong epoch))
                return;
            byte[] body = ReadRemaining(reader);
            if (!SharedWorkFrameCodec.TryDecodeDelta(body, out SharedWorkDeltaFrame delta))
                return;

            WorldGameObject wgo = FindWgoByUniqueId(delta.TargetUniqueId);
            if (wgo != null && IsSharedWorkObjectDefinition(wgo) && HasSharedPartners())
                EnsureSharedWorkTracked(wgo, epoch);
            SharedWorkResult result = sharedWorkSum.Apply(delta, senderID.m_SteamID,
                SharedWorkContextOf(epoch, senderID.m_SteamID, IsLobbyPresent(senderID.m_SteamID)),
                SharedWorkFactsOf(wgo), Time.realtimeSinceStartup);
            if (!result.Summed || wgo == null)
                return;

            float hp = result.HpAfter;
            float hpBefore = wgo.hp;
            ApplyRemoteState(() =>
            {
                wgo.hp = hp;
                ShowOtherPlayersWork(wgo, hpBefore, hp);
                // The host applies a member's zero as a loss: no zero-HP activity runs here. The finisher is granted
                // its own death through the request and decision frames.
                if (hp <= 0f && result.Finished && !result.FinisherIsHost)
                    TryClearZeroHpLatch(wgo);
            });
        }

        // The host's HP and contributors, from the sub-type 31 dispatch. A member shows the host's HP minus its own
        // unconfirmed work, never below zero.
        internal void HandleSharedWorkHp(BinaryReader reader, CSteamID senderID)
        {
            if (IsHost || !CheckSequence(reader, senderID))
                return;
            if (!SteamP2PManager.IsExactCurrentLobbyOwner(senderID))
                return;
            if (!TryGetSharedSessionEpoch(out ulong epoch))
                return;
            byte[] body = ReadRemaining(reader);
            if (!SharedWorkFrameCodec.TryDecodeHp(body, out SharedWorkHpFrame frame) || frame.Incarnation != epoch)
                return;

            WorldGameObject wgo = FindWgoByUniqueId(frame.TargetUniqueId);
            if (wgo == null || !string.Equals(wgo.obj_id, frame.TargetObjId, StringComparison.Ordinal) ||
                !IsSharedWorkObject(wgo))
                return;

            float shown = frame.Hp;
            if (sharedWorkLedgers.TryGetValue(frame.TargetUniqueId, out SharedWorkMemberLedger ledger))
            {
                uint confirmed = SharedWorkOverlay.ConfirmedSequenceFor(frame.Contributors, LocalSteamId());
                ledger.Confirm(confirmed);
                shown = ledger.DisplayedHp(frame.Hp, confirmed);
            }
            // A host zero is the final HP: the member's ledger is released, and the copy shows zero. A zero is written:
            // at zero the copy asks the host through the death round, as the host's own zero does. The round grants
            // only the finisher; any other copy is refused and its latch clears (decision 106).
            if (frame.Hp <= 0f && sharedWorkLedgers.Remove(frame.TargetUniqueId))
                CoopMod.Logger.LogInfo($"{SharedWorkLogPrefix} Released member ledger uid={frame.TargetUniqueId}: the host's final HP is zero");
            float written = frame.Hp <= 0f || shown < 0f ? 0f : shown;
            float before = wgo.hp;
            ApplyRemoteState(() => wgo.hp = written);
            ShowOtherPlayersWork(wgo, before, written);
        }

        /// <summary>
        /// Another player's work just lowered this object's HP here: the object
        /// shows the hit as it does for this player's own (a tree shakes). The
        /// body lives in the product-only CombatSync.WorkPresentation.cs.
        /// </summary>
        partial void ShowOtherPlayersWork(WorldGameObject wgo, float hpBefore, float hpAfter);

        // ---- Death request and grant (ObjectDeathPort) ----

        /// <summary>
        /// Whether the host grants this request for a shared object. An object the
        /// host does not track is not shared work and keeps the round as built. A
        /// tracked object is granted only to its finisher, and only once its sum has
        /// reached zero.
        /// </summary>
        internal bool MayAdmitSharedWorkFinish(long uniqueId, string objId, ulong actor)
        {
            if (!sharedWorkSum.TryReadFinish(uniqueId, out bool tracked, out bool dead, out ulong finisher))
                return true;
            return tracked && dead && finisher != 0UL && finisher == actor;
        }

        // Drops a departed peer's contributor entries, from the same point as the other per-peer records.
        private void ForgetSharedWorkActor(ulong peerSteamId) => sharedWorkSum.ForgetActor(peerSteamId);

        // Session change: every shared-work record and ledger is discarded with the other shared state.
        private void ResetSharedWorkState()
        {
            sharedWorkSum.Reset();
            sharedWorkLedgers.Clear();
            nextHostWorkSequence = 0U;
            lastSharedWorkFlushTime = 0f;
            mobShotWindowTarget = null;
            mobShotWindowEpoch = 0UL;
            mobShotCopiesDropped = 0;
        }
    }
}
