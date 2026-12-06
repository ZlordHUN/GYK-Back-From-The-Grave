using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        internal const byte SubStorySpawner = 10;
        private readonly Dictionary<MobSpawner, Dictionary<ulong, uint>> storySpawnerSequences = new Dictionary<MobSpawner, Dictionary<ulong, uint>>();
        private sealed class PendingStorySpawner
        {
            internal byte[] Payload;
            internal ActorOperationSessionBinding Session;
            internal CharacterActorContext Actor;
            internal GameSave Save;
            internal object World;
            internal string Tag, Id;
            internal Vector3 Position;
            internal float NextAt, ExpiresAt;
            internal object SequenceOperation;
        }
        private readonly Dictionary<MobSpawner, PendingStorySpawner> pendingStorySpawners = new Dictionary<MobSpawner, PendingStorySpawner>();

        // Called at the delayed Flow_ActivateSpawners callback boundary, BEFORE
        // vanilla clears/destroys its old mobs. Dungeon generation is a different
        // native path and is deliberately not intercepted here.
        internal static bool BeforeStorySpawner(MobSpawner spawner)
        {
            var online = OnlineCoopManager.Instance;
            if (online?.IsOnlineCoopEnabled != true) return true;
            if (!IsTutorialSpawner(spawner)) return true;
            var save = MainGame.me?.save;
            var world = WorldMap.objs;
            var sync = Instance;
            if (sync == null || !sync.EnsureMobSession(force: true)) return false;
            if (!ReferenceEquals(save, MainGame.me?.save) || !ReferenceEquals(world, WorldMap.objs) ||
                !ValidStorySpawner(spawner) || !ReferenceEquals(
                    FindStorySpawner(spawner.custom_tag, spawner.spawner_id, spawner.transform.position), spawner)) return false;
            if (online.IsHost) return true;
            if (!(CutsceneSyncPatches.HasLocalNpcVisualAuthority() ||
                  NpcInteractionSyncPatches.HasLocalNpcVisualAuthority())) return false;
            sync.RequestStorySpawner(spawner);
            return false;
        }

        private void RequestStorySpawner(MobSpawner spawner)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null) return;
            if (!ValidStorySpawner(spawner) || !TutorialIsActive() || NextSequence == uint.MaxValue ||
                pendingStorySpawners.ContainsKey(spawner) || pendingStorySpawners.Count >= 16) return;
            var session = mobSession;
            var save = mobSave;
            var world = mobWorld;
            string tag = spawner.custom_tag;
            string id = spawner.spawner_id;
            Vector3 position = spawner.transform.position;
            if (!ReferenceEquals(FindStorySpawner(tag, id, position), spawner) ||
                !TryResolveMobCandidate(session.LocalActorSteamId, out _, out CharacterActorContext actor) ||
                !EnsureMobSession(force: true) || !ReferenceEquals(session, mobSession) ||
                !ReferenceEquals(save, mobSave) || !ReferenceEquals(world, mobWorld)) return;
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence) ||
                sequence == uint.MaxValue) return;
            using (var stream = new MemoryStream(256))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubStorySpawner);
                writer.Write(sequence + 1U);
                writer.Write(session.LobbyId);
                writer.Write(session.Epoch);
                writer.Write(tag);
                writer.Write(id);
                writer.Write(position.x); writer.Write(position.y); writer.Write(position.z);
                writer.Flush();
                pendingStorySpawners[spawner] = new PendingStorySpawner { Payload = stream.ToArray(),
                    Session = session, Actor = actor, Save = save, World = world, Tag = tag, Id = id,
                    Position = position, NextAt = Time.realtimeSinceStartup,
                    ExpiresAt = Time.realtimeSinceStartup + 5f, SequenceOperation = sequenceOperation };
            }
            TickStorySpawnerRequests(Time.realtimeSinceStartup);
        }

        private void TickStorySpawnerRequests(float now)
        {
            if (pendingStorySpawners.Count == 0) return;
            foreach (MobSpawner spawner in new List<MobSpawner>(pendingStorySpawners.Keys))
            {
                if (!pendingStorySpawners.TryGetValue(spawner, out PendingStorySpawner pending)) continue;
                if (now >= pending.ExpiresAt || now < pending.ExpiresAt - 5f ||
                    !IsSyncSequenceOperationCurrent(pending.SequenceOperation) ||
                    !ReferenceEquals(pending.Save, MainGame.me?.save) || !ReferenceEquals(pending.World, WorldMap.objs) ||
                    !IsActorCurrent(pending.Actor) || !ReferenceEquals(pending.Session, mobSession) || IsHost ||
                    !ReferenceEquals(FindStorySpawner(pending.Tag, pending.Id, pending.Position), spawner))
                { pendingStorySpawners.Remove(spawner); continue; }
                if (now < pending.NextAt || !EnsureMobSession(force: true) || !ReferenceEquals(pending.Session, mobSession)) continue;
                if (!IsActorCurrent(pending.Actor) || !ReferenceEquals(pending.Save, MainGame.me?.save) ||
                    !ReferenceEquals(pending.World, WorldMap.objs) ||
                    !ReferenceEquals(FindStorySpawner(pending.Tag, pending.Id, pending.Position), spawner))
                { pendingStorySpawners.Remove(spawner); continue; }
                pending.NextAt = now + 1f;
                // The transport's void API cannot confirm delivery. Repeat the
                // SAME operation for at most five seconds; the host consumes its
                // sequence only once the canonical task and native target exist.
                SteamP2PManager.Instance?.SendCombatSyncToHost(pending.Payload,
                    () => IsSyncSequenceOperationCurrent(pending.SequenceOperation));
            }
        }

        private void HandleStorySpawner(BinaryReader reader, CSteamID sender)
        {
            if (reader.BaseStream.Length > 1200 || !EnsureMobSession(force: true) || !IsHost) return;
            var session = mobSession;
            var save = mobSave;
            var world = mobWorld;
            uint sequence = reader.ReadUInt32();
            ulong lobby = reader.ReadUInt64(), epoch = reader.ReadUInt64();
            string tag = BoundedBinaryReads.ReadString(reader), id = BoundedBinaryReads.ReadString(reader);
            var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            if (!WgoFieldUpdatePolicy.IsFiniteValue(position.x) ||
                !WgoFieldUpdatePolicy.IsFiniteValue(position.y) ||
                !WgoFieldUpdatePolicy.IsFiniteValue(position.z)) return;
            if (reader.BaseStream.Position != reader.BaseStream.Length ||
                sequence == 0 ||
                lobby != session.LobbyId || epoch != session.Epoch ||
                sender.m_SteamID == session.LocalActorSteamId ||
                !OnlineCoopManager.Instance.IsRemotePlayer(sender) ||
                !(CutsceneSyncPatches.IsRemoteNpcVisualAuthority(sender) ||
                  NpcInteractionSyncPatches.IsRemoteNpcVisualAuthority(sender)) ||
                !SteamIdCharacterResolver.TryResolve(sender, out SteamIdCharacterHandle handle, out _) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(handle, out CharacterActorContext actor, out _)) return;
            MobSpawner spawner = FindStorySpawner(tag, id, position);
            if (!ValidStorySpawner(spawner) || !IsTutorialSpawner(spawner) || !TutorialIsActive() ||
                !EnsureMobSession(force: true) ||
                !ReferenceEquals(session, mobSession) || !ReferenceEquals(save, mobSave) ||
                !ReferenceEquals(world, mobWorld) || !IsActorCurrent(actor) ||
                !ReferenceEquals(FindStorySpawner(tag, id, position), spawner)) return;
            if (!storySpawnerSequences.TryGetValue(spawner, out Dictionary<ulong, uint> sequences))
            {
                if (storySpawnerSequences.Count >= 16) return;
                sequences = new Dictionary<ulong, uint>();
                storySpawnerSequences[spawner] = sequences;
            }
            if (sequences.TryGetValue(sender.m_SteamID, out uint previous) && unchecked((int)(sequence - previous)) <= 0) return;
            // Consume before native callbacks. Both a retransmission and a nested
            // delivery must not reset/respawn this encounter twice.
            sequences[sender.m_SteamID] = sequence;
            if (spawner.spawned_mobs != null)
                foreach (WorldGameObject mob in new List<WorldGameObject>(spawner.spawned_mobs))
                {
                    if (!ReferenceEquals(save, MainGame.me?.save) ||
                        !ReferenceEquals(world, WorldMap.objs) || !IsActorCurrent(actor)) return;
                    if (mob != null) mob.DestroyMe();
                }
            if (!EnsureMobSession(force: true) || !ReferenceEquals(session, mobSession) ||
                !ReferenceEquals(FindStorySpawner(tag, id, position), spawner) || !IsActorCurrent(actor)) return;
            spawner.spawned_mobs = new List<WorldGameObject>();
            spawner.ActivateSpawner();
            CoopMod.Logger.LogInfo("[CombatSync] Host activated story spawner: tag='" + tag +
                "', spawner='" + id + "', origin=" + sender.m_SteamID);
        }

        // A released origin's next membership restarts its counter while the
        // lobby, host and epoch stay the same. Kept, this per-spawner fence
        // would drop the rejoiner's request until its counter passed the mark
        // of the departed incarnation. Only the current receiver retires the
        // entry, and only on an explicit release; the other origins' marks and
        // this player's own pending requests are not touched.
        protected override void OnPeerSequencesForgotten(ulong peerSteamId)
        {
            if (peerSteamId == 0UL || !ReferenceEquals(Instance, this)) return;
            ForgetStorySpawnerOrigin(peerSteamId);
            ForgetDropClaimRequester(peerSteamId);
            ForgetObjectDeathActor(peerSteamId);
            ForgetCombatReachPeer(peerSteamId);
            ForgetSharedHitActor(peerSteamId);
        }

        // The spawner table is bounded and refuses a further spawner when it
        // is full, so a spawner whose last origin was released gives its slot
        // back instead of holding it until the mob targets reset.
        private void ForgetStorySpawnerOrigin(ulong peerSteamId)
        {
            List<MobSpawner> emptied = null;
            foreach (KeyValuePair<MobSpawner, Dictionary<ulong, uint>> entry in storySpawnerSequences)
            {
                if (!entry.Value.Remove(peerSteamId) || entry.Value.Count != 0) continue;
                if (emptied == null) emptied = new List<MobSpawner>();
                emptied.Add(entry.Key);
            }
            if (emptied == null) return;
            for (int i = 0; i < emptied.Count; i++)
                storySpawnerSequences.Remove(emptied[i]);
        }

        private static bool TutorialIsActive() => MainGame.me?.save?.known_npcs?
            .GetNPC("npc_blacksmith")?.GetQuestState("blacksmith_slimes") == KnownNPC.TaskState.State.Visible;

        internal static bool IsTutorialSpawner(MobSpawner spawner)
        {
            if (spawner == null || string.IsNullOrEmpty(spawner.spawner_id)) return false;
            var definition = GameBalance.me?.GetDataOrNull<SpawnerDefinition>(spawner.spawner_id);
            if (definition?.mobs == null || definition.mobs.Count == 0 || definition.mobs.Count > 8) return false;
            foreach (var mob in definition.mobs)
                if (mob == null || mob.mob_name != "slime_test" || mob.mobs_count < 1 || mob.mobs_count > 8)
                    return false;
            return true;
        }

        private static bool ValidStorySpawner(MobSpawner spawner) =>
            spawner != null && spawner.gameObject.activeInHierarchy &&
            ValidSpawnerText(spawner.custom_tag) && ValidSpawnerText(spawner.spawner_id);

        private static bool ValidSpawnerText(string value) => !string.IsNullOrEmpty(value) &&
            value.Length <= 128 && value.IndexOf('\0') < 0;

        private static MobSpawner FindStorySpawner(string tag, string id, Vector3 position)
        {
            if (!ValidSpawnerText(tag) || !ValidSpawnerText(id) ||
                float.IsNaN(position.x) || float.IsInfinity(position.x) ||
                float.IsNaN(position.y) || float.IsInfinity(position.y) ||
                float.IsNaN(position.z) || float.IsInfinity(position.z)) return null;
            // Spawner IDs are allocated during each world's initial scan; use the
            // exact authored tag/type/location, not a client-allocated runtime UID.
            MobSpawner found = null;
            foreach (MobSpawner candidate in WorldMap.GetMobSpawnersByCustomTag(tag))
            {
                if (!ValidStorySpawner(candidate) || candidate.spawner_id != id ||
                    (candidate.transform.position - position).sqrMagnitude > 0.01f) continue;
                if (found != null) return null; // ambiguous authoring is not authority
                found = candidate;
            }
            return found;
        }
    }
}
