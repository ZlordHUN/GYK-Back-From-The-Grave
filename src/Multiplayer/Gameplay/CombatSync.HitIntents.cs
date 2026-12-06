using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Host-arbitrated melee hits on shared mobs (decisions 79-81, CA). A
    /// member's native hit on a mob runs at once and sends a hit intent
    /// (sub-type 17) with the HP it took off. The host applies each claim to the
    /// mob's canonical HP through <see cref="HitArbitrationModel"/> and
    /// broadcasts the canonical HP and verdict (sub-type 18); every intent gets
    /// an answer. A member shows its canonical HP minus the claims in flight.
    /// A mob's death is decided by the host's died verdict: the named killer
    /// runs its own death with its drops, and every other machine presents the
    /// death from that verdict. A death claim on a shared mob is refused.
    /// A mob the host cannot track (the model is full, or its HP is above its
    /// maximum) is a legacy mob: every machine keeps today's absolute HP path
    /// and claims for it. Offline play, single-player play and a host with no
    /// members keep the native path.
    ///
    /// The host measures where the attacker stood for every hit it applies, as the
    /// host sees the attacker's avatar, and the model observes the range without
    /// refusing for it (CA Q7, P2D-S9). A hit whose attacker the host cannot place
    /// is observed as unplaced. Tool work and projectiles are not covered.
    /// </summary>
    public partial class CombatSync
    {
        internal const byte SubHitIntent = 17;
        internal const byte SubCanonicalHp = 18;

        /// <summary>PLACEHOLDER. A member's claim with no answer is dropped after this many seconds.</summary>
        internal const float SharedClaimTimeoutSeconds = 10f;

        // Host: the arbiter for one session incarnation, the targets it tracks with
        // the zone each was tracked in, the mobs it refused as legacy, and the
        // revision counter of its untracked answers.
        private HitArbitrationModel sharedHitModel;
        private readonly Dictionary<long, string> hostTrackedZones = new Dictionary<long, string>();
        private readonly HashSet<long> legacyMobs = new HashSet<long>();
        private readonly Dictionary<long, ulong> untrackedRevisions = new Dictionary<long, ulong>();

        // The killer named for each shared mob that died, on every peer. Zero means
        // the death had no killer that could take the drops.
        private readonly Dictionary<long, ulong> sharedKillers = new Dictionary<long, ulong>();

        // The named killers whose granted run has been set up: a second verdict for
        // the same death must not run it again.
        private readonly HashSet<long> grantedDeaths = new HashSet<long>();

        // Member: what this game knows of each shared mob it hit or was told about.
        private sealed class SharedClaim
        {
            internal ulong Operation;
            internal float Damage;
            internal float SentAt;
        }

        private sealed class SharedMobView
        {
            internal long Uid;
            internal string ObjId;
            internal ulong LastRevision;
            internal bool HasCanonical;
            internal float CanonicalHp;
            internal bool DeathPending;
            internal bool DeathGranted;
            internal bool Legacy;
            internal readonly List<SharedClaim> InFlight = new List<SharedClaim>();
        }

        private readonly Dictionary<long, SharedMobView> sharedMobViews = new Dictionary<long, SharedMobView>();
        private ulong nextSharedOperation;

        // The native hit in progress on a mob this game is hitting, and its HP before the hit.
        private WorldGameObject sharedHitWindowTarget;
        private float sharedHitWindowBefore;

        // The member's granted death run, which the pre-zero prefix lets through once.
        private WorldGameObject sharedMobDeathBypass;

        /// <summary>
        /// Whether a mob is shared for this game: the host tracks it, a member has a
        /// non-legacy view of it, or the host has recorded its death. Only online.
        /// </summary>
        internal bool IsSharedMobTarget(WorldGameObject wgo)
        {
            if (!IsOnline || !IsSharedMobCandidate(wgo))
                return false;
            return IsKnownSharedMob(wgo.unique_id);
        }

        private bool IsKnownSharedMob(long uid)
        {
            if (legacyMobs.Contains(uid))
                return false;
            return (sharedHitModel != null && hostTrackedZones.ContainsKey(uid)) ||
                (sharedMobViews.TryGetValue(uid, out SharedMobView view) && !view.Legacy) ||
                sharedKillers.ContainsKey(uid);
        }

        private static bool IsSharedMobCandidate(WorldGameObject wgo)
        {
            return wgo != null && !wgo.is_player && !wgo.is_removed && wgo.obj_def != null &&
                wgo.obj_def.type == ObjectDefinition.ObjType.Mob && !DungeonMirrorMarks.IsMirror(wgo);
        }

        // A host with no member has no one to arbitrate for; it keeps the native path.
        private static bool HasSharedPartners()
        {
            var lobby = SteamLobbyManager.Instance;
            return lobby != null && lobby.GetLobbyMemberCount() > 1;
        }

        private static bool TryGetSharedSessionEpoch(out ulong epoch)
        {
            epoch = 0UL;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding binding) ||
                binding == null || binding.HostSteamId == 0UL || binding.Epoch == 0UL)
                return false;
            epoch = binding.Epoch;
            return true;
        }

        private ulong NextSharedOperation()
        {
            nextSharedOperation = nextSharedOperation == ulong.MaxValue ? 1UL : nextSharedOperation + 1UL;
            return nextSharedOperation;
        }

        // ---- Hooks from the native hit (CombatSyncPatches, CombatComponent.HitOther) ----

        /// <summary>
        /// Opens the window of one native hit on a mob. While it is open the HP
        /// writes of that hit are not queued: the window's end sends the claim
        /// (member), or applies the canonical HP or queues the legacy write (host).
        /// </summary>
        internal void BeginSharedMobNativeHit(WorldGameObject victim)
        {
            sharedHitWindowTarget = null;
            if (!IsOnline || !IsSharedMobCandidate(victim))
                return;
            if (legacyMobs.Contains(victim.unique_id))
                return;
            if (IsHost)
            {
                if (!HasSharedPartners())
                    return;
            }
            else if (sharedMobViews.TryGetValue(victim.unique_id, out SharedMobView view) && view.Legacy)
            {
                return;
            }
            sharedHitWindowTarget = victim;
            sharedHitWindowBefore = victim.hp;
        }

        /// <summary>Closes the window that <see cref="BeginSharedMobNativeHit"/> opened.</summary>
        internal void EndSharedMobNativeHit(WorldGameObject victim, bool hit)
        {
            if (sharedHitWindowTarget == null || !ReferenceEquals(sharedHitWindowTarget, victim))
            {
                sharedHitWindowTarget = null;
                return;
            }

            sharedHitWindowTarget = null;
            if (!hit || victim == null || victim.is_removed)
                return;
            float nativeDamage = sharedHitWindowBefore - victim.hp;
            float claim = HitArbitrationPolicy.CanonicalizeNativeDamage(nativeDamage, GetWgoMaxHp(victim));
            if (!(claim > 0f))
                return;

            if (IsHost)
                HostApplyOwnHit(victim, sharedHitWindowBefore, claim);
            else
                SendMemberHit(victim, claim);
        }

        /// <summary>
        /// The HP setter's decision for a shared mob. True when the write is handled
        /// here and must not be queued: a hit in progress, a host's non-hit write
        /// (applied as canonical), or a member's non-hit write (kept local). The
        /// host's canonical value is written through <paramref name="value"/>.
        /// </summary>
        internal bool TryTakeSharedMobHpWrite(WorldGameObject wgo, ref float value)
        {
            if (!IsOnline || !IsSharedMobCandidate(wgo))
                return false;
            if (ReferenceEquals(sharedHitWindowTarget, wgo))
                return true;
            if (!IsKnownSharedMob(wgo.unique_id))
                return false;
            if (!IsHost || sharedHitModel == null || !hostTrackedZones.ContainsKey(wgo.unique_id))
                return true;

            if (!sharedHitModel.SetCanonicalHp(wgo.unique_id, value) ||
                !sharedHitModel.TryRead(wgo.unique_id, out float hp, out _, out ulong revision, out bool dead))
                return true;
            value = hp;
            ulong killer = dead && hp <= 0f ? LocalSteamId() : 0UL;
            if (dead)
                sharedKillers[wgo.unique_id] = killer;
            SendCanonical(wgo, 0UL, 0UL, revision, hp, HitVerdict.Applied, HitRefusal.None,
                dead && hp <= 0f, killer);
            if (dead)
                ReleaseHostTarget(wgo.unique_id);
            return true;
        }

        /// <summary>
        /// The pre-zero prefix for a member's shared mob. True when the local zero is
        /// held for the host's verdict. False for the granted run, the host, and every
        /// object that is not a non-legacy shared mob.
        /// </summary>
        internal bool TryDeferSharedMobDeath(WorldGameObject wgo)
        {
            if (wgo == null || ReferenceEquals(sharedMobDeathBypass, wgo))
                return false;
            if (!IsOnline || IsHost || !IsSharedMobCandidate(wgo) || wgo.hp > 0f)
                return false;
            if (!sharedMobViews.TryGetValue(wgo.unique_id, out SharedMobView view) || view.Legacy)
                return false;
            view.DeathPending = true;
            return true;
        }

        /// <summary>
        /// Admits one incoming death claim. A claim on a shared mob is refused: the
        /// host's verdict is the only death for it, so its arrival order cannot
        /// matter. True for every other object (legacy and non-shared mobs).
        /// </summary>
        internal bool MayAdmitSharedMobDeathClaim(WorldGameObject wgo, ulong claimant)
        {
            if (wgo == null || !IsOnline || !IsSharedMobCandidate(wgo))
                return true;
            return !IsKnownSharedMob(wgo.unique_id);
        }

        /// <summary>True when a member's HP entry for this object is refused, because the object is shared.</summary>
        internal bool IsSharedMobHpRefused(WorldGameObject wgo)
        {
            return IsSharedMobTarget(wgo);
        }

        /// <summary>Ends the shared state of a peer that left: the host releases its claims.</summary>
        internal void ForgetSharedHitActor(ulong peerSteamId)
        {
            ForgetSharedWorkActor(peerSteamId);
            if (peerSteamId == 0UL || sharedHitModel == null)
                return;
            sharedHitModel.ReleaseActor(peerSteamId);
        }

        // ---- Frames ----

        // The host's hit, from the sub-type 17 dispatch (member to host). Every intent
        // of a live shared mob gets an answer; an intent for an object that does not
        // exist here has no state to answer with and expires on the member.
        internal void HandleSharedHitIntent(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            byte[] body = ReadRemaining(reader);
            if (!HitIntentFrameCodec.TryDecodeIntent(body, out HitIntentFrame intent))
                return;
            if (!IsHost || !TryGetSharedSessionEpoch(out ulong epoch) || intent.Incarnation != epoch)
                return;

            long uid = intent.TargetUniqueId;
            WorldGameObject wgo = FindWgoByUniqueId(uid);
            if (!IsSharedMobCandidate(wgo) || !string.Equals(wgo.obj_id, intent.TargetObjId, StringComparison.Ordinal))
                return;

            if (wgo.is_dead || wgo.hp <= 0f)
            {
                sharedKillers.TryGetValue(uid, out ulong known);
                AnswerUntrackedIntent(senderID.m_SteamID, intent.OperationId, wgo, HitRefusal.DeadTarget,
                    died: true, killer: known);
                return;
            }

            if (legacyMobs.Contains(uid) || !EnsureHostTracked(wgo, wgo.hp))
            {
                HitRefusal refusal = legacyMobs.Contains(uid) || sharedHitModel.TargetCount < HitArbitrationModel.MaximumTargets
                    ? HitRefusal.UnknownTarget
                    : HitRefusal.TargetLimit;
                legacyMobs.Add(uid);
                AnswerUntrackedIntent(senderID.m_SteamID, intent.OperationId, wgo, refusal, died: false, killer: 0UL);
                return;
            }

            bool present = IsLobbyPresent(senderID.m_SteamID);
            HitIntent hit = PlaceSharedHit(new HitIntent
            {
                Attacker = senderID.m_SteamID,
                OperationId = intent.OperationId,
                Incarnation = intent.Incarnation,
                AttackerPresent = present,
                TargetUniqueId = uid,
                DamageClaim = intent.DamageClaim,
                PositionsMeasured = false,
                AttackerX = 0f,
                AttackerY = 0f,
                TargetX = 0f,
                TargetY = 0f
            }, null, wgo);
            HitResult result = sharedHitModel.Apply(hit, Time.realtimeSinceStartup);
            ObserveSharedHit(wgo, hit, result);
            AnswerSharedHit(senderID.m_SteamID, intent.OperationId, wgo, result);
        }

        // The canonical HP and verdict, from the sub-type 18 dispatch (host to member).
        internal void HandleSharedCanonicalHp(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            byte[] body = ReadRemaining(reader);
            if (!HitIntentFrameCodec.TryDecodeCanonical(body, out CanonicalHpFrame frame))
                return;
            if (!TryGetSharedSessionEpoch(out ulong epoch) || frame.Incarnation != epoch)
                return;
            ApplySharedCanonical(frame);
        }

        private static byte[] ReadRemaining(BinaryReader reader)
        {
            long left = reader.BaseStream.Length - reader.BaseStream.Position;
            return left <= 0L ? null : reader.ReadBytes((int)left);
        }

        private static bool IsLobbyPresent(ulong steamId)
        {
            return steamId != 0UL && SteamP2PManager.Instance?.IsCurrentLobbyMember(new CSteamID(steamId)) == true;
        }

        private void SendMemberHit(WorldGameObject victim, float claim)
        {
            if (!TryGetSharedSessionEpoch(out ulong epoch))
                return;
            ulong operation = NextSharedOperation();
            var frame = new HitIntentFrame
            {
                Incarnation = epoch,
                OperationId = operation,
                TargetUniqueId = victim.unique_id,
                TargetObjId = victim.obj_id,
                DamageClaim = claim
            };
            if (!HitIntentFrameCodec.TryEncodeIntent(frame, out byte[] body))
                return;

            SharedMobView view = ViewOf(victim.unique_id, victim.obj_id);
            view.InFlight.Add(new SharedClaim { Operation = operation, Damage = claim, SentAt = Time.realtimeSinceStartup });
            SendSharedFrame(SubHitIntent, body, toHost: true);
        }

        private void SendSharedFrame(byte subType, byte[] body, bool toHost)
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
                byte[] payload = stream.ToArray();
                if (toHost)
                    SteamP2PManager.Instance?.SendCombatSyncToHost(payload,
                        () => IsSyncSequenceOperationCurrent(operation));
                else
                    SteamP2PManager.Instance?.BroadcastCombatSync(payload,
                        () => IsSyncSequenceOperationCurrent(operation));
            }
        }

        private void SendCanonical(WorldGameObject wgo, ulong attacker, ulong operation, ulong revision,
            float hp, HitVerdict verdict, HitRefusal refusal, bool died, ulong killer)
        {
            var frame = new CanonicalHpFrame
            {
                Incarnation = sharedHitModel?.Incarnation ?? 0UL,
                Attacker = attacker,
                OperationId = operation,
                TargetUniqueId = wgo.unique_id,
                TargetObjId = wgo.obj_id,
                Revision = revision,
                Hp = hp,
                Verdict = verdict,
                Refusal = refusal,
                Died = died,
                Killer = killer
            };
            if (!HitIntentFrameCodec.TryEncodeCanonical(frame, out byte[] body))
                return;
            SendSharedFrame(SubCanonicalHp, body, toHost: false);
        }

        // ---- Host ----

        // hpBefore is the mob's HP before the native subtract: the model is seeded with it.
        private void HostApplyOwnHit(WorldGameObject victim, float hpBefore, float claim)
        {
            if (legacyMobs.Contains(victim.unique_id))
                return;
            if (!EnsureHostTracked(victim, hpBefore))
            {
                // Untrackable: this mob is legacy from now on. Its native subtract was not
                // queued, so the absolute value goes out now, as today's path does.
                HitRefusal refusal = sharedHitModel != null && sharedHitModel.TargetCount >= HitArbitrationModel.MaximumTargets
                    ? HitRefusal.TargetLimit
                    : HitRefusal.UnknownTarget;
                legacyMobs.Add(victim.unique_id);
                AnswerUntrackedIntent(LocalSteamId(), 0UL, victim, refusal, died: false, killer: 0UL);
                QueueWgoHpChange(victim.unique_id, victim.hp);
                return;
            }

            ulong operation = NextSharedOperation();
            ulong self = LocalSteamId();
            // The host's own hit is measured from its own avatar, the one place the host reads for itself.
            HitIntent hit = PlaceSharedHit(new HitIntent
            {
                Attacker = self,
                OperationId = operation,
                Incarnation = sharedHitModel.Incarnation,
                AttackerPresent = true,
                TargetUniqueId = victim.unique_id,
                DamageClaim = claim,
                PositionsMeasured = false,
                AttackerX = 0f,
                AttackerY = 0f,
                TargetX = 0f,
                TargetY = 0f
            }, MainGame.me?.player, victim);
            HitResult result = sharedHitModel.Apply(hit, Time.realtimeSinceStartup);
            ObserveSharedHit(victim, hit, result);
            AnswerSharedHit(self, operation, victim, result);
        }

        // The host's own measurement of one shared hit (P2D-S9). The attacker is the explicit actor (the host's own
        // avatar), or the avatar the host holds for the authenticated sender; a claim carries no position and none
        // is read. The target is the mob as this machine has it. A hit whose attacker the host cannot place, or
        // whose positions cannot be read, stays unplaced, which the model already observes without refusing. The
        // model never refuses for what is measured here, so nothing in this helper can change an answer.
        private HitIntent PlaceSharedHit(HitIntent hit, WorldGameObject actor, WorldGameObject target)
        {
            try
            {
                if (target != null && TryGetClaimantPlane(hit.Attacker, actor, out float actorX, out float actorY))
                {
                    Vector3 targetPosition = target.transform.position;
                    hit.AttackerX = actorX;
                    hit.AttackerY = actorY;
                    hit.TargetX = targetPosition.x;
                    hit.TargetY = targetPosition.y;
                    hit.PositionsMeasured = true;
                }
            }
            catch
            {
                // A position that cannot be read leaves the hit unplaced.
            }

            return hit;
        }

        // Builds the answer, broadcasts it and applies it to the host's own copy. The
        // killer is named only when it is still in the lobby (decision 81): a killer
        // that left gets no drops, and the verdict names nobody.
        private void AnswerSharedHit(ulong attacker, ulong operation, WorldGameObject wgo, HitResult result)
        {
            // An early refusal (for example a departed attacker) has no model state. Its default Hp is zero,
            // not a canonical result, so it must not be broadcast or applied to the live mob.
            if (wgo == null || !result.HasTargetState) return;
            long uid = wgo.unique_id;
            ulong killer = 0UL;
            if (result.Died)
                killer = IsLobbyPresent(result.Killer) || result.Killer == LocalSteamId() ? result.Killer : 0UL;
            else if (result.Verdict == HitVerdict.Refused && result.Hp <= 0f && sharedKillers.TryGetValue(uid, out ulong known))
                killer = known;

            bool died = result.Died || (result.Hp <= 0f && result.Verdict != HitVerdict.Applied && sharedKillers.ContainsKey(uid));
            var frame = new CanonicalHpFrame
            {
                Incarnation = sharedHitModel.Incarnation,
                Attacker = attacker,
                OperationId = operation,
                TargetUniqueId = uid,
                TargetObjId = wgo.obj_id,
                Revision = result.Revision,
                Hp = result.Hp,
                Verdict = result.Verdict,
                Refusal = result.Refusal,
                Died = died,
                Killer = killer
            };
            if (!HitIntentFrameCodec.TryEncodeCanonical(frame, out byte[] body))
                return;
            SendSharedFrame(SubCanonicalHp, body, toHost: false);
            ApplySharedCanonical(frame);
            if (result.Died)
                ReleaseHostTarget(uid);
        }

        // Answers an intent the model never saw (untracked, legacy, or dead): the
        // verdict names the refusal, and the host's own HP as the canonical state.
        // Its revision comes from a per-mob counter, so a member never mistakes it
        // for an older state.
        private void AnswerUntrackedIntent(ulong attacker, ulong operation, WorldGameObject wgo,
            HitRefusal refusal, bool died, ulong killer)
        {
            long uid = wgo.unique_id;
            untrackedRevisions.TryGetValue(uid, out ulong counter);
            counter = counter == ulong.MaxValue ? ulong.MaxValue : counter + 1UL;
            untrackedRevisions[uid] = counter;
            var frame = new CanonicalHpFrame
            {
                Incarnation = sharedHitModel?.Incarnation ?? 0UL,
                Attacker = attacker,
                OperationId = operation,
                TargetUniqueId = uid,
                TargetObjId = wgo.obj_id,
                Revision = counter,
                Hp = Math.Max(0f, wgo.hp),
                Verdict = HitVerdict.Refused,
                Refusal = refusal,
                Died = died,
                Killer = killer
            };
            if (!TryGetSharedSessionEpoch(out ulong epoch))
                return;
            frame.Incarnation = epoch;
            if (!HitIntentFrameCodec.TryEncodeCanonical(frame, out byte[] body))
                return;
            SendSharedFrame(SubCanonicalHp, body, toHost: false);
            ApplySharedCanonical(frame);
        }

        private bool EnsureHostTracked(WorldGameObject wgo, float hp)
        {
            if (!TryGetSharedSessionEpoch(out ulong epoch))
                return false;
            if (sharedHitModel == null || sharedHitModel.Incarnation != epoch)
            {
                sharedHitModel = new HitArbitrationModel(epoch);
                hostTrackedZones.Clear();
            }

            long uid = wgo.unique_id;
            if (hostTrackedZones.ContainsKey(uid))
                return true;
            if (!sharedHitModel.AddTarget(uid, hp, GetWgoMaxHp(wgo)))
                return false;
            hostTrackedZones[uid] = wgo.GetMyWorldZoneId();
            return true;
        }

        private void ReleaseHostTarget(long uid)
        {
            if (sharedHitModel != null)
                sharedHitModel.RemoveTarget(uid);
            hostTrackedZones.Remove(uid);
        }

        // ---- Both sides: apply a canonical state ----

        private void ApplySharedCanonical(CanonicalHpFrame frame)
        {
            WorldGameObject wgo = FindWgoByUniqueId(frame.TargetUniqueId);
            if (wgo == null || !string.Equals(wgo.obj_id, frame.TargetObjId, StringComparison.Ordinal))
                return;
            ulong self = LocalSteamId();
            bool refusedUntracked = frame.Verdict == HitVerdict.Refused &&
                (frame.Refusal == HitRefusal.TargetLimit || frame.Refusal == HitRefusal.UnknownTarget);
            SharedMobView view = null;
            if (!IsHost)
            {
                view = ViewOf(frame.TargetUniqueId, wgo.obj_id);
                if (refusedUntracked)
                {
                    // Every machine learns the mob is legacy. The member that asked takes
                    // today's path for its own claim: the absolute value goes out now.
                    view.Legacy = true;
                    view.DeathPending = false;
                    if (frame.Attacker != 0UL && frame.Attacker == self)
                    {
                        // The host's HP minus the claims still in flight and this refused claim,
                        // which the native subtract already took here: the absolute value of today's path.
                        float remaining = 0f;
                        foreach (SharedClaim claim in view.InFlight)
                            remaining += claim.Damage;
                        view.InFlight.Clear();
                        float legacyHp = Math.Max(0f, frame.Hp - remaining);
                        ApplyRemoteState(() => { wgo.hp = legacyHp; });
                        QueueWgoHpChange(frame.TargetUniqueId, legacyHp);
                    }
                    return;
                }

                if (view.Legacy)
                    return;
                if (frame.Attacker != 0UL && frame.Attacker == self)
                    view.InFlight.RemoveAll(claim => claim.Operation == frame.OperationId);
                if (frame.Revision < view.LastRevision)
                    return;
                view.LastRevision = frame.Revision;
                view.HasCanonical = true;
                view.CanonicalHp = frame.Hp;
            }
            else if (refusedUntracked)
            {
                // The host's own copy already holds this HP (its native state).
                return;
            }

            if (frame.Died || frame.Hp <= 0f)
            {
                sharedKillers[frame.TargetUniqueId] = frame.Killer;
                if (view != null)
                    view.DeathPending = false;
                bool namedKiller = frame.Died && frame.Killer != 0UL && frame.Killer == self;
                if (namedKiller)
                {
                    // The named killer runs its own death, and its drops, from the next
                    // update. Its copy's zero is set and its latch cleared, so the native
                    // activity runs only through that granted run.
                    if (!grantedDeaths.Contains(frame.TargetUniqueId))
                    {
                        grantedDeaths.Add(frame.TargetUniqueId);
                        view = view ?? ViewOf(frame.TargetUniqueId, wgo.obj_id);
                        view.DeathGranted = true;
                    }
                    ApplyRemoteState(() =>
                    {
                        wgo.hp = 0f;
                        TryClearZeroHpLatch(wgo);
                    });
                    return;
                }

                // Every other machine presents the death from the host's verdict: the
                // loss path, with no drops here. Nobody else's claim is needed.
                PresentSharedMobDeathAsRemote(wgo);
                return;
            }

            if (view != null)
            {
                if (view.DeathPending)
                    view.DeathPending = false;
                RebaseSharedMob(wgo, view);
                return;
            }

            float hp = frame.Hp;
            ApplyRemoteState(() =>
            {
                wgo.hp = hp;
                TryClearZeroHpLatch(wgo);
            });
        }

        // The death as a remote death: the record suppresses this machine's drops and
        // awards, and the dying animation (or, for a mob without one, the zero-health
        // activity under that record) plays the presentation here. Same steps as the
        // admitted death claim of a remote death in HandleWgoDeathAnimation.
        private void PresentSharedMobDeathAsRemote(WorldGameObject wgo)
        {
            if (!IsSharedMobCandidate(wgo))
                return;
            bool isDefaultType = IsDefaultTypeObject(wgo);
            bool dying = WgoEffectAdmissionPolicy.UsesDyingPresentation(
                isDefaultType, !isDefaultType && HasDyingTrigger(wgo));
            ApplyRemoteState(() =>
            {
                wgo.hp = 0f;
                if (dying)
                {
                    wgo.is_dead = true;
                    NoteRemoteDeath(wgo);
                    TryClearZeroHpLatch(wgo);
                    PlayDyingPresentation(wgo);
                    return;
                }

                NoteRemoteDeath(wgo);
                TryClearZeroHpLatch(wgo);
                BeginRemoteDeathZeroHpActivity(wgo);
                try
                {
                    wgo.DoZeroHPActivity();
                }
                finally
                {
                    EndRemoteDeathZeroHpActivity();
                }
            });
        }

        // The dying presentation of a remote death (HandleWgoDeathAnimation's tail).
        private static void PlayDyingPresentation(WorldGameObject wgo)
        {
            if (wgo.components == null)
                return;
            if (wgo.components.character != null && wgo.components.character.enabled)
            {
                var character = wgo.components.character;
                if (character.attack != null && character.attack.performing_attack)
                    character.attack.InterruptAttack();
                character.StopMovement();
                character.SetAnimationState(CharAnimState.Dying, ItemDefinition.ItemType.None);
                if (character.body != null)
                    character.body.bodyType = RigidbodyType2D.Static;
            }

            if (wgo.components.animator != null)
            {
                try { wgo.components.animator.SetTrigger("do_dying"); }
                catch { }
            }

            if (wgo.components.combat != null && wgo.components.combat.combat_colliders != null)
            {
                foreach (var cc in wgo.components.combat.combat_colliders)
                {
                    if (cc != null) cc.gameObject.SetActive(false);
                }
            }
        }

        // A member's HP is its canonical HP minus the claims still in flight.
        private void RebaseSharedMob(WorldGameObject wgo, SharedMobView view)
        {
            if (!view.HasCanonical || view.Legacy || !string.Equals(wgo.obj_id, view.ObjId, StringComparison.Ordinal))
                return;
            float inFlight = 0f;
            foreach (SharedClaim claim in view.InFlight)
                inFlight += claim.Damage;
            float hp = Math.Max(0f, view.CanonicalHp - inFlight);
            ApplyRemoteState(() =>
            {
                wgo.hp = hp;
                if (hp > 0f)
                    TryClearZeroHpLatch(wgo);
            });
        }

        private SharedMobView ViewOf(long uid, string objId)
        {
            if (!sharedMobViews.TryGetValue(uid, out SharedMobView view))
            {
                view = new SharedMobView { Uid = uid, ObjId = objId };
                sharedMobViews[uid] = view;
            }
            return view;
        }

        // ---- Per frame ----

        /// <summary>
        /// Runs a granted death, drops claims that were never answered, and frees the
        /// state of objects that are gone or changed zone. Called from the sync update,
        /// outside any remote apply.
        /// </summary>
        internal void TickSharedHitState(float now)
        {
            if (sharedMobViews.Count > 0)
            {
                var views = new List<SharedMobView>(sharedMobViews.Values);
                foreach (SharedMobView view in views)
                {
                    WorldGameObject wgo = FindWgoByUniqueId(view.Uid);
                    if (!IsSharedMobCandidate(wgo) || !string.Equals(wgo.obj_id, view.ObjId, StringComparison.Ordinal))
                    {
                        sharedMobViews.Remove(view.Uid);
                        continue;
                    }

                    if (view.DeathGranted)
                    {
                        view.DeathGranted = false;
                        if (wgo.hp <= 0f)
                            RunGrantedSharedMobDeath(wgo);
                    }

                    int before = view.InFlight.Count;
                    view.InFlight.RemoveAll(claim => now - claim.SentAt >= SharedClaimTimeoutSeconds);
                    if (view.InFlight.Count != before)
                        RebaseSharedMob(wgo, view);
                }
            }

            if (sharedHitModel != null && hostTrackedZones.Count > 0)
            {
                var tracked = new List<long>(hostTrackedZones.Keys);
                foreach (long uid in tracked)
                {
                    WorldGameObject wgo = FindWgoByUniqueId(uid);
                    if (!IsSharedMobCandidate(wgo) || wgo.GetMyWorldZoneId() != hostTrackedZones[uid])
                        ReleaseHostTarget(uid);
                }
            }

            PruneMobRecords(legacyMobs);
            PruneMobRecords(sharedKillers);
            PruneMobRecords(untrackedRevisions);
            PruneMobRecords(grantedDeaths);
        }

        // Forgets the records of mobs that are gone.
        private void PruneMobRecords(HashSet<long> records)
        {
            var gone = new List<long>();
            foreach (long uid in records)
            {
                if (FindWgoByUniqueId(uid) == null)
                    gone.Add(uid);
            }

            foreach (long uid in gone)
                records.Remove(uid);
        }

        private void PruneMobRecords<T>(Dictionary<long, T> records)
        {
            var gone = new List<long>();
            foreach (long uid in records.Keys)
            {
                if (FindWgoByUniqueId(uid) == null)
                    gone.Add(uid);
            }

            foreach (long uid in gone)
                records.Remove(uid);
        }

        private void RunGrantedSharedMobDeath(WorldGameObject wgo)
        {
            WorldGameObject previous = sharedMobDeathBypass;
            sharedMobDeathBypass = wgo;
            try
            {
                wgo.DoPreZeroHPActivity();
            }
            finally
            {
                sharedMobDeathBypass = previous;
            }
        }

        // Holder: the arbitration model for the floor mobs this machine holds, for one session incarnation (d-floor2b5).
        private HitArbitrationModel floorHitModel;

        /// <summary>
        /// The holder's judgment of one occupant's claim on its own native mob (d-floor2b5). The model is rebuilt
        /// for each session incarnation, and its rules are in <see cref="DungeonFloorHitJudgment"/>.
        /// </summary>
        internal HitResult JudgeFloorMobHit(WorldGameObject mob, ulong attacker, ulong operation, ulong epoch, float damage)
        {
            if (floorHitModel == null || floorHitModel.Incarnation != epoch)
                floorHitModel = new HitArbitrationModel(epoch);
            return DungeonFloorHitJudgment.Judge(floorHitModel, mob.unique_id, mob.hp, GetWgoMaxHp(mob),
                attacker, operation, epoch, damage, Time.realtimeSinceStartup);
        }

        // Forgets a floor mob the holder killed, so its state cannot refuse a later hit on the same unique id.
        internal void ReleaseFloorMobTarget(long uniqueId)
        {
            if (floorHitModel != null)
                floorHitModel.RemoveTarget(uniqueId);
        }

        /// <summary>
        /// The holder's own lethal hit on a floor mob it judged for an occupant (d-floor2b5). The zero is set
        /// without a broadcast, and the granted run runs the native death from the next sync update, so the
        /// death claim names this machine. The verdict names the occupant as killer.
        /// </summary>
        internal void GrantOwnMobDeath(WorldGameObject wgo)
        {
            if (wgo == null || grantedDeaths.Contains(wgo.unique_id))
                return;
            grantedDeaths.Add(wgo.unique_id);
            sharedKillers[wgo.unique_id] = LocalSteamId();
            ViewOf(wgo.unique_id, wgo.obj_id).DeathGranted = true;
            ApplyRemoteState(() =>
            {
                wgo.hp = 0f;
                TryClearZeroHpLatch(wgo);
            });
        }

        // ---- Reset ----

        /// <summary>Drops every shared-hit record. The host's model is rebuilt for its next incarnation.</summary>
        internal void ResetSharedHitState()
        {
            sharedHitModel = null;
            hostTrackedZones.Clear();
            legacyMobs.Clear();
            untrackedRevisions.Clear();
            sharedKillers.Clear();
            grantedDeaths.Clear();
            sharedMobViews.Clear();
            sharedHitWindowTarget = null;
            sharedMobDeathBypass = null;
            floorHitModel = null;
            ResetSharedWorkState();
        }
    }
}
