using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        private sealed class MobTarget
        {
            internal WorldGameObject Mob;
            internal WorldGameObject Player;
            internal CharacterActorContext Actor;
            internal ulong SteamId;
            internal float SelectedAt;
            internal float RefreshedAt;
            internal float SentAt = float.NegativeInfinity;
            internal uint Sequence;
            internal bool HasSequence;
        }

        private sealed class MobCandidate
        {
            internal WorldGameObject Player;
            internal CharacterActorContext Actor;
            internal string Zone;
        }

        private readonly Dictionary<long, MobTarget> mobTargets = new Dictionary<long, MobTarget>();
        private readonly List<long> staleMobTargets = new List<long>();
        private ActorOperationSessionBinding mobSession;
        private CharacterActorContext mobHostActor;
        private GameSave mobSave;
        private object mobWorld;
        private float lastMobRefresh;
        private float lastMobSessionCheck = float.NegativeInfinity;
        private float lastMobCandidateRefresh = float.NegativeInfinity;
        private readonly Dictionary<ulong, MobCandidate> mobCandidates = new Dictionary<ulong, MobCandidate>();
        private ActorOperationSessionBinding retiredMobWorldSession;
        private uint lastMobTargetSequence;
        private bool hasMobTargetSequence;

        private void ResetMobTargets()
        {
            // This is the real session/world teardown boundary. Clear canonical mob HP and
            // shared-work ledgers before a later world can reuse any WGO unique id.
            ResetSharedHitState();
            storySpawnerSequences.Clear();
            pendingStorySpawners.Clear();
            // Teardown is not authority to reuse this world's epoch. A temporary
            // receiver pause is handled separately and does not retire a live world.
            // Preserve its tombstone across disable -> load -> enable so queued
            // host packets cannot bind to a new save after the old references clear.
            if (mobSession != null)
                retiredMobWorldSession = mobSession;
            mobTargets.Clear();
            staleMobTargets.Clear();
            mobSession = null;
            mobHostActor = null;
            mobSave = null;
            mobWorld = null;
            lastMobRefresh = float.NegativeInfinity;
            lastMobSessionCheck = float.NegativeInfinity;
            lastMobCandidateRefresh = float.NegativeInfinity;
            mobCandidates.Clear();
            lastMobTargetSequence = 0U;
            hasMobTargetSequence = false;
        }

        internal static bool IsTargetableMob(WorldGameObject mob) =>
            mob != null && !mob.is_removed && !mob.is_player && mob.obj_def?.type == ObjectDefinition.ObjType.Mob &&
            mob.unique_id > 0L && mob.gameObject.activeInHierarchy && !mob.is_dead && mob.hp > 0f;

        internal static bool IsMobTargetingActive => Instance?.IsSyncEnabled == true &&
            OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;

        internal object CaptureMobFollowBinding() => EnsureMobSession(force: true) ? mobSession : null;

        internal bool IsCurrentMobFollowBinding(object binding) =>
            binding != null && EnsureMobSession() && ReferenceEquals(mobSession, binding);

        // One admitted world load is permitted per actor-session epoch. Keep the
        // actual local save/world instances too: no cached target survives unload,
        // reload, host replacement, or re-admission even if a UID is reused.
        private bool EnsureMobSession(bool force = false)
        {
            var online = OnlineCoopManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            if (!IsSyncEnabled || online?.IsOnlineCoopEnabled != true || !MainGame.game_started ||
                MainGame.me?.save == null || WorldMap.objs == null || lobby?.IsInLobby != true)
            {
                ResetMobTargets();
                return false;
            }
            if (mobSession != null &&
                (!ReferenceEquals(mobSave, MainGame.me.save) || !ReferenceEquals(mobWorld, WorldMap.objs) ||
                 !IsActorCurrent(mobHostActor)))
            {
                // Observe replacement even while subscriptions/world sync are paused.
                ResetMobTargets();
                return false;
            }
            if (!IsStateReceiverReady || MainGame.game_starting || GameLoadSync.Instance?.IsWaitingForSync == true)
            {
                // Subscription replacement and initial-sync waits are not a new
                // world. Deny all authority while paused, but retain the original
                // binding and receive sequence so readiness can safely recover.
                lastMobSessionCheck = lastMobCandidateRefresh = lastMobRefresh = float.NegativeInfinity;
                mobCandidates.Clear();
                return false;
            }
            // AI reads are presentation-only. Native/Steam/roster queries are
            // bounded to the refresh cadence; receive and damage force validation.
            if (!force && mobSession != null &&
                Time.realtimeSinceStartup >= lastMobSessionCheck &&
                Time.realtimeSinceStartup - lastMobSessionCheck < 0.2f &&
                ReferenceEquals(mobSave, MainGame.me.save) && ReferenceEquals(mobWorld, WorldMap.objs) &&
                IsActorCurrent(mobHostActor))
                return true;

            ulong local = SteamUser.GetSteamID().m_SteamID;
            CSteamID host = lobby.GetLobbyOwner();
            if (!ActorOperationSession.TryGetCurrent(lobby.CurrentLobbyID.m_SteamID, local,
                    host.m_SteamID, out ActorOperationSessionBinding session, out _) ||
                online.IsHost != (session.HostSteamId == local) ||
                !SteamIdCharacterResolver.TryResolve(host, out SteamIdCharacterHandle hostHandle, out _) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(hostHandle,
                    out CharacterActorContext currentHost, out _))
            {
                ResetMobTargets();
                return false;
            }

            if (ReferenceEquals(retiredMobWorldSession, session)) return false;
            if (ReferenceEquals(mobSession, session) &&
                (!ReferenceEquals(mobSave, MainGame.me.save) || !ReferenceEquals(mobWorld, WorldMap.objs) ||
                 !IsActorCurrent(mobHostActor)))
            {
                // This epoch grants only its original loaded world. Replacing it
                // requires a new admitted session, not rebinding queued targets.
                retiredMobWorldSession = session;
                ResetMobTargets();
                return false;
            }

            if (!ReferenceEquals(mobSession, session) || !ReferenceEquals(mobSave, MainGame.me.save) ||
                !ReferenceEquals(mobWorld, WorldMap.objs) || !IsActorCurrent(mobHostActor))
            {
                ResetMobTargets();
                mobSession = session;
                mobSave = MainGame.me.save;
                mobWorld = WorldMap.objs;
                mobHostActor = currentHost;
            }
            lastMobSessionCheck = Time.realtimeSinceStartup;
            return true;
        }

        private static bool IsActorCurrent(CharacterActorContext actor)
        {
            // Admission validation is read-only. Do not enter a different actor
            // merely to inspect a presentation target during another actor scope.
            return actor != null && actor.TryResume(out _, out _);
        }

        private static string MobZone(WorldGameObject wgo)
        {
            try { return wgo.GetMyWorldZoneId() ?? string.Empty; }
            catch { return wgo.cur_zone ?? string.Empty; }
        }

        private bool TryResolveMobCandidate(ulong steamId,
            out WorldGameObject player, out CharacterActorContext actor)
        {
            player = null;
            actor = null;
            if (mobSession == null || steamId == 0UL) return false;
            CSteamID peer = new CSteamID(steamId);
            if (!SteamIdCharacterResolver.TryResolve(peer, out SteamIdCharacterHandle handle, out _) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(handle, out actor, out _)) return false;
            if (steamId == mobSession.LocalActorSteamId)
            {
                // A joining keeper is held for its starting data: not a candidate,
                // and a host target message naming it is dropped by this check.
                if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(handle, out player, out _) ||
                    player.hp <= 0f || JoinHoldProtection.IsLocalKeeperHeld(player)) return false;
            }
            else
            {
                var online = OnlineCoopManager.Instance;
                // The host keeps a still-joining peer out of its candidates. A client
                // has no per-peer join state, so this never excludes anyone there.
                if (!online.IsRemotePlayer(peer) || JoinHoldProtection.IsRemoteKeeperHeld(steamId)) return false;
                player = online.GetRemotePlayer(peer);
            }
            // Remote avatars supply position/death presentation, never canonical
            // inventory/HP. The real local owner independently validates life at damage time.
            return player != null && player.is_player && player.gameObject.activeInHierarchy &&
                !player.is_dead && player.components?.character?.anim_state != CharAnimState.Dying &&
                IsActorCurrent(actor);
        }

        private void RefreshMobCandidates(float now)
        {
            if (now >= lastMobCandidateRefresh && now - lastMobCandidateRefresh < 0.2f) return;
            lastMobCandidateRefresh = now;
            mobCandidates.Clear();
            AddMobCandidate(mobSession.LocalActorSteamId);
            var peers = OnlineCoopManager.Instance.GetRemotePlayersSnapshot();
            for (int i = 0; i < peers.Count && i < 3; i++) AddMobCandidate(peers[i].Key.m_SteamID);
        }

        private void AddMobCandidate(ulong id)
        {
            if (TryResolveMobCandidate(id, out WorldGameObject player, out CharacterActorContext actor))
                mobCandidates[id] = new MobCandidate { Player = player, Actor = actor, Zone = MobZone(player) };
        }

        internal WorldGameObject ResolveMobTarget(WorldGameObject mob)
        {
            if (!IsTargetableMob(mob) || !EnsureMobSession()) return null;
            RefreshMobCandidates(Time.realtimeSinceStartup);
            if (IsHost) SelectHostMobTarget(mob, Time.realtimeSinceStartup);
            else if (IsFloorMobPickedHere(mob)) SelectFloorMobTarget(mob, Time.realtimeSinceStartup);
            if (!mobTargets.TryGetValue(mob.unique_id, out MobTarget target) ||
                !ReferenceEquals(target.Mob, mob) || !IsActorCurrent(target.Actor) ||
                !MobTargetPolicy.HasLiveLease(Time.realtimeSinceStartup, target.RefreshedAt) ||
                !mobCandidates.TryGetValue(target.SteamId, out MobCandidate candidate) ||
                !IsActorCurrent(candidate.Actor) || !ReferenceEquals(target.Player, candidate.Player) ||
                target.Player == null || target.Player.is_dead || !target.Player.gameObject.activeInHierarchy)
                return null;
            // The candidate list is cached for a fraction of a second; a keeper that became
            // held after it was built, or a selection made before the hold began, must not
            // be handed to native AI for even one more read.
            if (JoinHoldProtection.IsLocalKeeperHeld(target.Player) ||
                (IsHost && JoinHoldProtection.IsRemoteKeeperHeld(target.SteamId))) return null;
            return target.Player;
        }

        private void SelectHostMobTarget(WorldGameObject mob, float now)
        {
            if (!mobTargets.TryGetValue(mob.unique_id, out MobTarget target))
            {
                if (mobTargets.Count >= MobTargetPolicy.MaximumTargets) return;
                target = new MobTarget { Mob = mob, SelectedAt = float.NegativeInfinity };
                mobTargets.Add(mob.unique_id, target);
            }
            if (!ReferenceEquals(target.Mob, mob))
            {
                target = new MobTarget { Mob = mob, SelectedAt = float.NegativeInfinity };
                mobTargets[mob.unique_id] = target;
            }
            if (now >= target.SelectedAt && now - target.SelectedAt < 0.2f) return;
            target.SelectedAt = now;
            ulong selected = 0UL;
            float distance = float.PositiveInfinity;
            WorldGameObject chosen = null;
            CharacterActorContext chosenActor = null;
            string zone = MobZone(mob);
            foreach (var candidate in mobCandidates)
                ConsiderMobCandidate(mob, zone, candidate.Key, candidate.Value, ref selected,
                    ref distance, ref chosen, ref chosenActor);
            bool changed = target.SteamId != selected || !ReferenceEquals(target.Player, chosen) ||
                (selected != 0UL && !IsActorCurrent(target.Actor));
            target.SteamId = selected;
            target.Player = chosen;
            target.Actor = chosenActor;
            target.RefreshedAt = now;
            if (changed || now - target.SentAt >= MobTargetPolicy.RefreshSeconds)
                SendMobTarget(mob, target, now);
        }

        private void ConsiderMobCandidate(WorldGameObject mob, string zone, ulong steamId,
            MobCandidate candidate, ref ulong selected,
            ref float distance, ref WorldGameObject chosen, ref CharacterActorContext actor)
        {
            WorldGameObject player = candidate.Player;
            if (player == null || !IsActorCurrent(candidate.Actor) ||
                !string.Equals(zone, candidate.Zone, StringComparison.Ordinal)) return;
            float candidateDistance = (player.transform.position - mob.transform.position).sqrMagnitude;
            if (!MobTargetPolicy.Prefer(steamId, candidateDistance, selected, distance)) return;
            selected = steamId;
            distance = candidateDistance;
            chosen = player;
            actor = candidate.Actor;
        }

        private void RefreshMobTargets(float now)
        {
            if (!EnsureMobSession() || now - lastMobRefresh < 0.2f) return;
            lastMobRefresh = now;
            RefreshMobCandidates(now);
            staleMobTargets.Clear();
            foreach (var pair in mobTargets)
            {
                MobTarget target = pair.Value;
                if (!IsTargetableMob(target.Mob) ||
                    !ReferenceEquals(FindWgoByUniqueId(pair.Key), target.Mob))
                    staleMobTargets.Add(pair.Key);
                else if (IsHost) SelectHostMobTarget(target.Mob, now);
                else if (IsFloorMobPickedHere(target.Mob)) SelectFloorMobTarget(target.Mob, now);
            }
            foreach (long key in staleMobTargets) mobTargets.Remove(key);
        }

        private void SendMobTarget(WorldGameObject mob, MobTarget target, float now)
        {
            if (mobSession == null || NextSequence == uint.MaxValue) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;
            using (var stream = new MemoryStream(128))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubMobTarget);
                writer.Write(sequence);
                writer.Write(mobSession.LobbyId);
                writer.Write(mobSession.Epoch);
                writer.Write(mob.unique_id);
                writer.Write(mob.obj_id ?? string.Empty);
                writer.Write(target.SteamId);
                writer.Flush();
                SteamP2PManager.Instance?.BroadcastCombatSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }
            target.SentAt = now;
        }

        // Largest object id a mob target frame may name. The read refuses a
        // longer declared length before it allocates the string.
        private const int MaxMobTargetObjIdChars = 128;

        // Reads the whole frame, then checks that nothing is left over. A
        // truncated, oversized or padded frame returns false, so the handler
        // refuses it before the session is ensured or any target changes.
        private static bool TryReadMobTargetFrame(
            BinaryReader reader, out uint sequence, out ulong lobby, out ulong epoch,
            out long uid, out string objId, out ulong selected)
        {
            sequence = 0U;
            lobby = 0UL;
            epoch = 0UL;
            uid = 0L;
            objId = null;
            selected = 0UL;
            try
            {
                sequence = reader.ReadUInt32();
                lobby = reader.ReadUInt64();
                epoch = reader.ReadUInt64();
                uid = reader.ReadInt64();
                if (!BoundedBinaryReads.TryReadString(reader, MaxMobTargetObjIdChars, out objId))
                    return false;
                selected = reader.ReadUInt64();
                return reader.BaseStream.Position == reader.BaseStream.Length;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        private void HandleMobTarget(BinaryReader reader, CSteamID sender)
        {
            if (reader.BaseStream.Length > 512) return;
            if (!TryReadMobTargetFrame(reader, out uint sequence, out ulong lobby, out ulong epoch,
                    out long uid, out string objId, out ulong selected)) return;
            if (!EnsureMobSession(force: true) || IsHost) return;
            ActorOperationSessionBinding expectedSession = mobSession;
            GameSave expectedSave = mobSave;
            object expectedWorld = mobWorld;
            mobTargets.TryGetValue(uid, out MobTarget previous);
            if (!MobTargetPolicy.AcceptsEnvelope(sender.m_SteamID, mobSession.HostSteamId,
                    lobby, mobSession.LobbyId, epoch, mobSession.Epoch, uid, sequence,
                    lastMobTargetSequence, hasMobTargetSequence) ||
                !OnlineCoopManager.Instance.IsRemotePlayer(sender) || !IsActorCurrent(mobHostActor)) return;
            WorldGameObject mob = FindWgoByUniqueId(uid);
            if (!IsTargetableMob(mob) || !string.Equals(mob.obj_id, objId, StringComparison.Ordinal) ||
                (previous != null && !ReferenceEquals(previous.Mob, mob))) return;
            // A floor enemy this machine judges takes its target from its own choice, never from the host (d-floor2b6).
            if (IsFloorMobPickedHere(mob)) return;
            WorldGameObject player = null;
            CharacterActorContext actor = null;
            if (selected != 0UL && (!TryResolveMobCandidate(selected, out player, out actor) ||
                !string.Equals(MobZone(mob), MobZone(player), StringComparison.Ordinal))) return;
            if (previous == null && mobTargets.Count >= MobTargetPolicy.MaximumTargets) return;
            if (!EnsureMobSession(force: true) || !ReferenceEquals(mobSession, expectedSession) ||
                !ReferenceEquals(mobSave, expectedSave) || !ReferenceEquals(mobWorld, expectedWorld) ||
                !ReferenceEquals(FindWgoByUniqueId(uid), mob)) return;
            // Install only after the entire bounded packet and current identities validate.
            lastMobTargetSequence = sequence;
            hasMobTargetSequence = true;
            mobTargets[uid] = new MobTarget { Mob = mob, Player = player, Actor = actor,
                SteamId = selected, RefreshedAt = Time.realtimeSinceStartup,
                Sequence = sequence, HasSequence = true };
        }

    }
}
