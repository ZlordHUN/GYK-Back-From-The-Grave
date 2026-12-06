using System;
using System.Collections.Generic;
using System.Globalization;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Utils;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Mirrors high-frequency visual state that is too granular for CharAnimState:
    /// SpriteRenderer sprite/flags plus child transform deltas on the player hierarchy.
    /// </summary>
    public class PlayerVisualSync : SyncBehaviour
    {
        public static PlayerVisualSync Instance => GetInstance<PlayerVisualSync>();

        private const float SendIntervalSeconds = 0.05f;
        private const float CarryHeartbeatSeconds = 0.25f;
        // Full resend exists to recover from any dropped unreliable deltas.
        // We avoid sending it more often than necessary because the full payload
        // (~3.8KB) exceeds Steam P2P's unreliable limit (~1100 bytes) and falls
        // back to reliable delivery — flooding the reliable channel every 2s was
        // a major source of avoidable network pressure during normal play.
        private const float FullResendIntervalSeconds = 15f;
        private const int MaxPayloadBytes = PlayerVisualPacketCodec.MaxPayloadBytes;
        private const int MaxEntries = PlayerVisualPacketCodec.MaxEntries;

        private readonly Dictionary<uint, string> lastSpriteSnapshot = new Dictionary<uint, string>();
        private readonly Dictionary<uint, string> lastTransformSnapshot = new Dictionary<uint, string>();
        private readonly List<string> capturedDeltas = new List<string>();
        private sealed class RemoteVisualState
        {
            public Transform Root;
            public Transform CharacterTransform;
            public VisualSyncHelpers.VisualHierarchyMap Map;
            public DeferredPlayerVisualBuffer Deferred;
            public bool DeferredAbandoned;
            public ActorOperationSessionBinding Session;
            public readonly PlayerCarryVisualCursor Carry = new PlayerCarryVisualCursor();
            public readonly PlayerVisualDeltaCursor Visuals = new PlayerVisualDeltaCursor();
            public Item CarryProjection;
        }
        private readonly Dictionary<ulong, RemoteVisualState> remoteStates =
            new Dictionary<ulong, RemoteVisualState>();
        private readonly List<KeyValuePair<ulong, RemoteVisualState>> deferredDrainStates =
            new List<KeyValuePair<ulong, RemoteVisualState>>();
        private bool drainingDeferredVisuals;
        private Dictionary<string, Sprite> spriteLibrary;

        private float nextSendAt;
        private float nextFullResendAt;
        private float nextCarryHeartbeatAt;
        private string lastCarryItemId;
        private Transform localRoot;
        private Transform localCharacterTransform;
        private VisualSyncHelpers.VisualHierarchyMap localMap;
        private float lastCharacterScaleX = 1f;
        private int spriteLibrarySize;
        // The pose counter of this sender's packets (payload version 4). It only moves forward.
        private uint localPoseSequence;

        public int SpriteLibrarySize => spriteLibrarySize;

        protected override string LogPrefix => "[PlayerVisualSync]";

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnPlayerVisualSyncReceived -= OnPlayerVisualSyncReceived;
                SteamP2PManager.Instance.OnPlayerVisualSyncReceived += OnPlayerVisualSyncReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnPlayerVisualSyncReceived -= OnPlayerVisualSyncReceived;
            }
        }

        protected override void OnSyncEnabled()
        {
            ResetMaps();
            if (ModConfig.EnablePlayerVisualSync != null && !ModConfig.EnablePlayerVisualSync.Value)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Disabled by config");
                return;
            }

            nextSendAt = 0f;
            nextFullResendAt = 0f;
        }

        protected override void OnSyncDisabled()
        {
            ResetMaps();
        }

        // A released peer's hierarchy map, deferred buffer and carry cursor
        // describe an avatar that is gone. Kept, they would be matched against
        // the next membership of the same Steam ID until fresh data replaced
        // them, and its restarted carry sequence would be refused.
        protected override void OnPeerSequencesForgotten(ulong peerSteamId)
        {
            if (peerSteamId == 0UL || !ReferenceEquals(Instance, this)) return;
            remoteStates.Remove(peerSteamId);
        }

        private void Update()
        {
            long __profStart = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try { UpdateInternal(); }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("PVS.Update", __profStart); }
        }

        private void UpdateInternal()
        {
            if (!IsSyncEnabled || !IsOnline) return;
            if (ModConfig.EnablePlayerVisualSync?.Value == false) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null) return;

            // Receive-side release is independent of this peer's send cadence.
            DrainDeferredVisualStates();
            if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
            if (OnlineCoopManager.Instance?.IsRedEyeIntroFormationActive == true)
            {
                nextFullResendAt = 0f;
                return;
            }

            if (Time.realtimeSinceStartup < nextSendAt) return;

            nextSendAt = Time.realtimeSinceStartup + SendIntervalSeconds;
            SendLocalVisualState(sequenceOperation);
        }

        private void SendLocalVisualState(object sequenceOperation)
        {
            if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
            // The real local source is intentionally hidden during the formation.
            // Do not publish its hidden renderers as the remote party avatar.
            if (OnlineCoopManager.Instance?.IsRedEyeIntroFormationActive == true)
            {
                nextFullResendAt = 0f;
                return;
            }
            if (!EnsureLocalMap()) return;
            var local = OnlineCoopManager.Instance?.LocalPlayerComponent ?? MainGame.me?.player?.components?.character?.player;
            if (local == null || local.transform != localRoot) return;
            var character = local.wgo?.components?.character;
            // The morgue-exit interaction adapter can synthesize a party corpse
            // from GetOverheadItem. Only actual local ownership is visual state.
            Item carry = character?.has_overhead == true ? character.GetOverheadItem() : null;
            string carryId = carry != null && carry.IsNotEmpty() ? carry.id : string.Empty;
            if (!PlayerVisualPacketCodec.IsValidCarryId(carryId)) return;

            bool fullSend = Time.realtimeSinceStartup >= nextFullResendAt;
            if (fullSend)
                nextFullResendAt = Time.realtimeSinceStartup + FullResendIntervalSeconds;

            var entries = CaptureDeltas(fullSend);
            float scaleX = localCharacterTransform != null ? localCharacterTransform.localScale.x : 1f;
            bool scaleChanged = Mathf.Abs(scaleX - lastCharacterScaleX) > 0.01f;

            if (!fullSend && entries.Count == 0 && !scaleChanged &&
                carryId == lastCarryItemId && Time.realtimeSinceStartup < nextCarryHeartbeatAt) return;

            var transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetStateReceiverSession(out var session) ||
                !IsCurrentLocalSource(local, character) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation)) { nextFullResendAt = 0f; return; }
            if (!TryReserveNextSequence(sequenceOperation, out uint reservedSequence) ||
                reservedSequence == uint.MaxValue) { nextFullResendAt = 0f; return; }
            uint sequence = reservedSequence + 1U;
            // The pose stamp comes from the same sources as the parity payload:
            // the sender's pose counter, the generic owner and the movement action.
            uint poseSequence = PlayerParityPoseStampCodec.NextPoseSequence(localPoseSequence);
            byte[] payload = PlayerVisualPacketCodec.Encode(new PlayerVisualPacket
            {
                Epoch = session.Epoch, Sequence = sequence, ScaleX = scaleX,
                PoseSequence = poseSequence,
                OwnerKind = PlayerParityPoseStampCodec.OwnerKindGeneric,
                ActionSequence = transport.CurrentLocalActionSequence(),
                CarryItemId = carryId, Entries = entries,
                CarryDropNetId = CombatSync.Instance?.GetCarryDropNetId(character, carry, session) ?? string.Empty
            });
            if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
            if (payload == null || payload.Length == 0 || payload.Length > MaxPayloadBytes)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refusing payload size {payload?.Length ?? 0}");
                return;
            }
            localPoseSequence = poseSequence;

            lastCharacterScaleX = scaleX;
            if (!transport.IsStateReceiverSessionBound(session) || !IsCurrentLocalSource(local, character) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation))
            { nextFullResendAt = 0f; return; }
            lastCarryItemId = carryId;
            nextCarryHeartbeatAt = Time.realtimeSinceStartup + CarryHeartbeatSeconds;
            transport.BroadcastPlayerVisualSync(payload,
                () => IsSyncSequenceOperationCurrent(sequenceOperation));
        }

        private bool IsCurrentLocalSource(PlayerComponent player, BaseCharacterComponent character)
        {
            var current = OnlineCoopManager.Instance?.LocalPlayerComponent ?? MainGame.me?.player?.components?.character?.player;
            return player != null && character != null && ReferenceEquals(current, player) && player.transform == localRoot &&
                ReferenceEquals(player.wgo?.components?.character, character) &&
                OnlineCoopManager.Instance?.IsRedEyeIntroFormationActive != true;
        }

        private List<string> CaptureDeltas(bool fullSend)
        {
            capturedDeltas.Clear();
            int requiredCapacity = localMap.SpriteCount + localMap.TransformCount;
            if (capturedDeltas.Capacity < requiredCapacity)
                capturedDeltas.Capacity = requiredCapacity;
            List<string> entries = capturedDeltas;

            foreach (var pair in localMap.Sprites)
            {
                uint hash = pair.Key;
                SpriteRenderer sr = pair.Value;
                string entry;
                if (sr == null)
                {
                    entry = $"{hash:X8}::0";
                }
                else
                {
                    string spriteName = sr.sprite != null ? SpriteNameNormalizer.Normalize(sr.sprite.name) : string.Empty;
                    byte flags = VisualSyncHelpers.PackSpriteFlags(sr);
                    entry = $"{hash:X8}:{spriteName}:{flags}";
                }

                if (fullSend || !lastSpriteSnapshot.TryGetValue(hash, out var previous) || previous != entry)
                {
                    entries.Add(entry);
                    lastSpriteSnapshot[hash] = entry;
                    if (entries.Count >= MaxEntries) return entries;
                }
            }

            foreach (var pair in localMap.Transforms)
            {
                uint hash = pair.Key;
                Transform transform = pair.Value;
                if (transform == null) continue;

                string entry = PackTransform(hash, transform);
                if (fullSend || !lastTransformSnapshot.TryGetValue(hash, out var previous) || previous != entry)
                {
                    entries.Add(entry);
                    lastTransformSnapshot[hash] = entry;
                    if (entries.Count >= MaxEntries) return entries;
                }
            }

            return entries;
        }

        private void OnPlayerVisualSyncReceived(CSteamID senderID, byte[] payload)
        {
            if (!IsSyncEnabled || payload == null || payload.Length == 0 || payload.Length > MaxPayloadBytes) return;
            if (!IsOnline) return;
            if (ModConfig.EnablePlayerVisualSync?.Value == false) return;
            var transport = SteamP2PManager.Instance;
            long stage = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            if (transport == null || !transport.TryGetStateReceiverSession(out var session) ||
                !PlayerVisualPacketCodec.TryDecode(payload, out var packet) || packet.Epoch != session.Epoch)
                return;
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("VS.Decode", stage);
            stage = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            OnlineCoopManager.Instance?.HandlePeerEnteredLobby(senderID);
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("VS.PeerEntered", stage);
            stage = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            RemoteVisualState state = null;
            bool mapped = transport.IsStateReceiverSessionBound(session) &&
                EnsureRemoteMap(senderID, session, out state);
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("VS.Map", stage);
            if (!mapped) return;

            try
            {
                stage = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
                bool havePlayer = TryGetCurrentRemotePlayer(senderID, state, out PlayerComponent player);
                GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("VS.RemotePlayer", stage);
                if (!havePlayer) return;
                // Raw deltas are ordered per key by the packet sequence. A packet
                // the cursor cannot order is refused whole, before its carry
                // identity or any other state for this packet is admitted.
                ulong incarnation = transport.GetRemoteSessionIncarnation(senderID.m_SteamID, out _);
                if (!state.Visuals.CanFilter(session.Epoch, incarnation, packet.Sequence,
                        packet.PoseSequence, packet.ScaleX, packet.Entries)) return;
                float characterScaleX = packet.ScaleX;
                var entries = packet.Entries;
                if (state.Carry.CanAccept(session.Epoch, packet))
                {
                    Item projection = state.CarryProjection;
                    if (!state.Carry.HasValue || state.Carry.ItemId != packet.CarryItemId)
                    {
                        if (!OnlineCoopManager.TryPrepareCarryVisual(packet.CarryItemId, out projection)) return;
                    }
                    if (!TryGetCurrentRemotePlayer(senderID, state, out player)) return;
                    if (state.Carry.TryAccept(session.Epoch, packet))
                    {
                        state.CarryProjection = projection;
                        // Ground removal and raised-arm/item projection share one
                        // admitted epoch/sequence; reliable DropCollect can arrive later.
                        CombatSync.Instance?.ApplyCarryDropRemoval(packet.CarryDropNetId, packet.CarryItemId);
                        if (!TryGetCurrentRemotePlayer(senderID, state, out player)) return;
                    }
                }
                // Recorded only here, after every refusal above, so a refused
                // packet consumes no raw-visual sequence either. From this point
                // only entries that no newer packet has already written remain.
                entries = new List<string>(packet.Entries.Count);
                if (!state.Visuals.TryFilter(session.Epoch, incarnation, packet.Sequence,
                        packet.PoseSequence, packet.ScaleX, packet.Entries, entries, out bool scaleIsNewest)) return;
                // The packet's own pose stamp, built only after the cursor admitted it. The
                // manager that owns the avatar's pose judges it once the entries are written.
                PoseStamp stamp = PoseStamp.FromFrame(
                    incarnation, packet.ActionSequence, packet.PoseSequence, (PresentationOwner)packet.OwnerKind);
                if (!scaleIsNewest)
                {
                    ApplyDelayedVisualState(senderID, state, player, entries, stamp);
                    return;
                }
                if (OnlineCoopManager.Instance.IsRedEyeFormationPresentationPlayer(player))
                {
                    DeferVisualState(state, characterScaleX, entries);
                    return;
                }

                // A peer can finish before us. Its first full normal snapshot
                // must replay before any newer delta received after our release.
                stage = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
                FlushDeferredVisualState(senderID, state);
                ApplyRemoteVisualState(senderID, state, characterScaleX, entries, 0, stamp, false);
                GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("VS.Apply", stage);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Failed to apply visual payload: {ex.Message}");
            }
        }

        // A packet older than the admitted scale: its own scale is obsolete, yet
        // the entries the cursor kept are still the newest value of their keys.
        // One of them can be the character transform, which also writes scale,
        // so the admitted scale is reasserted after those entries, not before.
        private void ApplyDelayedVisualState(
            CSteamID senderID, RemoteVisualState state, PlayerComponent player, List<string> entries,
            PoseStamp stamp)
        {
            float scaleX = state.Visuals.ScaleX;
            if (OnlineCoopManager.Instance.IsRedEyeFormationPresentationPlayer(player))
            {
                DeferVisualState(state, scaleX, entries);
                // A merge orders its scale before its own entries; a second,
                // entry-less merge moves the scale behind everything buffered.
                if (entries.Count > 0) DeferVisualState(state, scaleX, null);
                return;
            }

            FlushDeferredVisualState(senderID, state);
            ApplyRemoteVisualState(senderID, state, scaleX, entries, entries.Count, stamp, false);
        }

        private void DeferVisualState(RemoteVisualState state, float scaleX, List<string> entries)
        {
            if (state.DeferredAbandoned) return;
            if (state.Deferred == null)
                state.Deferred = new DeferredPlayerVisualBuffer(MaxEntries, MaxPayloadBytes);
            if (state.Deferred.TryMerge(scaleX, entries)) return;

            // Refuse the entire deferred projection instead of replaying a
            // truncated or obsolete mixture. Normal full resends remain the
            // bounded recovery path after an invalid/oversized accumulation.
            state.Deferred.Clear();
            state.DeferredAbandoned = true;
            CoopMod.Logger.LogWarning($"{LogPrefix} Discarded invalid or oversized deferred intro visuals; normal full-state recovery remains active");
        }

        private void DrainDeferredVisualStates()
        {
            if (drainingDeferredVisuals || remoteStates.Count == 0) return;
            drainingDeferredVisuals = true;
            try
            {
                deferredDrainStates.Clear();
                deferredDrainStates.AddRange(remoteStates);
                for (int i = 0; i < deferredDrainStates.Count; i++)
                {
                    var pair = deferredDrainStates[i];
                    CSteamID senderID = new CSteamID(pair.Key);
                    if (!TryGetCurrentRemotePlayer(senderID, pair.Value, out PlayerComponent player))
                    {
                        if (remoteStates.TryGetValue(pair.Key, out RemoteVisualState current) &&
                            ReferenceEquals(current, pair.Value))
                            remoteStates.Remove(pair.Key);
                        continue;
                    }
                    if (!OnlineCoopManager.Instance.IsRedEyeFormationPresentationPlayer(player))
                    {
                        try { FlushDeferredVisualState(senderID, pair.Value); }
                        catch (Exception ex)
                        {
                            CoopMod.Logger.LogWarning($"{LogPrefix} Failed to release deferred intro visuals: {ex.Message}");
                        }
                    }
                }
            }
            finally
            {
                deferredDrainStates.Clear();
                drainingDeferredVisuals = false;
            }
        }

        private void FlushDeferredVisualState(CSteamID senderID, RemoteVisualState state)
        {
            if (!CanApplyRemoteVisualState(senderID, state)) return;
            state.DeferredAbandoned = false;
            if (state.Deferred == null ||
                !state.Deferred.TryTake(out float scaleX, out List<string> entries, out int scaleIndex))
                return;
            // Formation held the avatar while these entries waited and has let go: they carry
            // no stamp of their own, so the current pose is applied again unconditionally.
            ApplyRemoteVisualState(senderID, state, scaleX, entries, scaleIndex, PoseStamp.Unknown, true);
            CoopMod.Logger.LogDebug($"{LogPrefix} Released {entries.Count} deferred intro visual entries for {senderID.m_SteamID}");
        }

        private bool TryGetCurrentRemotePlayer(
            CSteamID senderID, RemoteVisualState state, out PlayerComponent player)
        {
            player = null;
            if (!IsSyncEnabled || !IsOnline || state == null || state.Root == null ||
                ModConfig.EnablePlayerVisualSync?.Value == false ||
                SteamP2PManager.Instance?.IsStateReceiverSessionBound(state.Session) != true ||
                !remoteStates.TryGetValue(senderID.m_SteamID, out RemoteVisualState current) ||
                !ReferenceEquals(current, state))
                return false;
            player = OnlineCoopManager.Instance?.GetRemotePlayerComponent(senderID);
            return player != null && player.transform == state.Root;
        }

        private bool CanApplyRemoteVisualState(CSteamID senderID, RemoteVisualState state)
        {
            return TryGetCurrentRemotePlayer(senderID, state, out PlayerComponent player) &&
                !OnlineCoopManager.Instance.IsRedEyeFormationPresentationPlayer(player);
        }

        private void ApplyRemoteVisualState(
            CSteamID senderID, RemoteVisualState state, float scaleX,
            List<string> entries, int scaleIndex, PoseStamp stamp, bool forceReassert)
        {
            Func<bool> current = () => CanApplyRemoteVisualState(senderID, state);
            if (!current()) return;
            // Scale is transmitted before each packet's entries. Preserve that
            // ordering across the last-arrival merged sprite/transform keys.
            ApplyDeltas(state, entries, 0, scaleIndex, current);
            if (!current()) return;
            ApplyCharacterScale(state, scaleX);
            if (!current()) return;
            ApplyDeltas(state, entries, scaleIndex, entries.Count - scaleIndex, current);
            if (!current()) return;
            GameTimeSync.Instance?.ReapplyRemoteSleepPresentation(senderID);
            if (!current()) return;
            OnlineCoopManager.Instance?.ReconcileRemoteActionVisual(senderID);
            if (!current()) return;
            // After the entries and before the carry visual: a delayed packet's old tool or
            // attack sprites are put back to the current action's pose, then carry is restored.
            // A packet none of whose entries survived the cursor wrote no sprite or transform,
            // so it cannot have brought an old pose back and asks for nothing.
            if (forceReassert || entries.Count > 0)
            {
                OnlineCoopManager.Instance?.AfterRawVisualApplied(senderID, stamp, forceReassert);
                if (!current()) return;
            }
            ReapplyCarryVisual(senderID, state);
        }

        private void ReapplyCarryVisual(CSteamID senderID, RemoteVisualState state)
        {
            if (!state.Carry.HasValue || !CanApplyRemoteVisualState(senderID, state) ||
                FishingPresentationSync.Instance?.IsRemoteFishing(senderID) == true) return;
            var character = OnlineCoopManager.Instance.GetRemotePlayerComponent(senderID)?.wgo?.components?.character;
            OnlineCoopManager.ApplyFastCarryVisual(character, state.CarryProjection);
        }

        // The slow parity snapshot may predate a just-received pickup/drop. Once
        // this avatar has a fast baseline, only that lane owns the carried visual.
        internal bool OwnsCarryVisual(BaseCharacterComponent character)
        {
            if (character == null || !IsSyncEnabled || !IsOnline) return false;
            foreach (var pair in remoteStates)
            {
                if (pair.Value.Carry.HasValue &&
                    TryGetCurrentRemotePlayer(new CSteamID(pair.Key), pair.Value, out var player) &&
                    ReferenceEquals(player.wgo?.components?.character, character)) return true;
            }
            return false;
        }

        private bool EnsureLocalMap()
        {
            Transform currentRoot = OnlineCoopManager.Instance?.LocalPlayerComponent?.transform;
            if (currentRoot == null && MainGame.me?.player != null)
                currentRoot = MainGame.me.player.transform;

            if (currentRoot == null) return false;

            if (localRoot != currentRoot || localMap == null)
            {
                localRoot = currentRoot;
                localMap = VisualSyncHelpers.VisualHierarchyMap.From(localRoot, includeTransforms: true);
                localCharacterTransform = VisualSyncHelpers.FindChildByName(localRoot, "character");
                lastSpriteSnapshot.Clear();
                lastTransformSnapshot.Clear();
                nextFullResendAt = 0f;
                lastCarryItemId = null;
                CoopMod.Logger.LogInfo($"{LogPrefix} Local hierarchy indexed: sprites={localMap.SpriteCount}, transforms={localMap.TransformCount}");
            }

            return true;
        }

        private bool EnsureRemoteMap(
            CSteamID senderID,
            ActorOperationSessionBinding session,
            out RemoteVisualState state)
        {
            state = null;
            if (senderID == CSteamID.Nil)
                return false;

            Transform currentRoot = OnlineCoopManager.Instance
                ?.GetRemotePlayerComponent(senderID)
                ?.transform;
            if (currentRoot == null)
                return false;

            if (!remoteStates.TryGetValue(senderID.m_SteamID, out state) ||
                state == null || state.Root != currentRoot || state.Map == null ||
                !ReferenceEquals(state.Session, session))
            {
                state = new RemoteVisualState
                {
                    Root = currentRoot,
                    Session = session,
                    Map = VisualSyncHelpers.VisualHierarchyMap.From(
                        currentRoot,
                        includeTransforms: true),
                    CharacterTransform = VisualSyncHelpers.FindChildByName(
                        currentRoot,
                        "character")
                };
                remoteStates[senderID.m_SteamID] = state;
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Remote hierarchy indexed for " +
                    $"{senderID.m_SteamID}: sprites={state.Map.SpriteCount}, " +
                    $"transforms={state.Map.TransformCount}");
            }

            return true;
        }

        private void ApplyDeltas(
            RemoteVisualState state,
            List<string> entries, int start, int count, Func<bool> current)
        {
            long __profStart = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try { ApplyDeltasInternal(state, entries, start, count, current); }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("PVS.Apply", __profStart); }
        }

        private void ApplyDeltasInternal(
            RemoteVisualState state,
            List<string> entries, int start, int count, Func<bool> current)
        {
            if (entries == null || count == 0 || state?.Map == null) return;

            Dictionary<string, Sprite> sprites = GetSpriteLibrary();
            for (int i = start; i < start + count; i++)
            {
                if (!current()) return;
                string entry = entries[i];
                if (string.IsNullOrEmpty(entry)) continue;

                if (entry.StartsWith("T:", StringComparison.Ordinal))
                    ApplyTransformDelta(state, entry);
                else
                    VisualSyncHelpers.TryApplySpriteDelta(state.Map, entry, sprites);
            }
        }

        private static void ApplyTransformDelta(
            RemoteVisualState state,
            string entry)
        {
            string[] parts = entry.Split(':');
            if (parts.Length != 6) return;

            if (!uint.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hash)) return;
            if (state?.Map == null ||
                !state.Map.TryGetTransform(hash, out var transform) ||
                transform == null) return;

            if (TryParseVector3(parts[2], out var localPosition)) transform.localPosition = localPosition;
            if (TryParseQuaternion(parts[3], out var localRotation)) transform.localRotation = localRotation;
            if (TryParseVector3(parts[4], out var localScale)) transform.localScale = localScale;

            if (byte.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte activeFlag))
            {
                bool active = activeFlag != 0;
                if (transform.gameObject.activeSelf != active) transform.gameObject.SetActive(active);
            }
        }

        private static void ApplyCharacterScale(
            RemoteVisualState state,
            float scaleX)
        {
            if (state?.CharacterTransform == null) return;
            Vector3 scale = state.CharacterTransform.localScale;
            scale.x = scaleX;
            state.CharacterTransform.localScale = scale;
        }

        private Dictionary<string, Sprite> GetSpriteLibrary()
        {
            if (spriteLibrary != null) return spriteLibrary;

            spriteLibrary = VisualSyncHelpers.BuildSpriteLibrary();
            spriteLibrarySize = spriteLibrary.Count;
            CoopMod.Logger.LogInfo($"{LogPrefix} Sprite library indexed: {spriteLibrarySize}");
            return spriteLibrary;
        }

        private void ResetMaps()
        {
            localRoot = null;
            localCharacterTransform = null;
            localMap = null;
            remoteStates.Clear();
            lastSpriteSnapshot.Clear();
            lastTransformSnapshot.Clear();
            capturedDeltas.Clear();
            lastCharacterScaleX = 1f;
            lastCarryItemId = null;
            nextCarryHeartbeatAt = 0f;
        }

        private static string PackTransform(uint hash, Transform transform)
        {
            Vector3 p = transform.localPosition;
            Quaternion r = transform.localRotation;
            Vector3 s = transform.localScale;
            byte active = transform.gameObject.activeSelf ? (byte)1 : (byte)0;
            return $"T:{hash:X8}:{F(p.x)},{F(p.y)},{F(p.z)}:{F(r.x)},{F(r.y)},{F(r.z)},{F(r.w)}:{F(s.x)},{F(s.y)},{F(s.z)}:{active}";
        }

        private static string F(float value) => value.ToString("R", CultureInfo.InvariantCulture);

        private static bool TryParseVector3(string value, out Vector3 result)
        {
            result = Vector3.zero;
            string[] parts = value.Split(',');
            if (parts.Length != 3) return false;
            if (!TryParseFloat(parts[0], out float x) || !TryParseFloat(parts[1], out float y) || !TryParseFloat(parts[2], out float z)) return false;
            result = new Vector3(x, y, z);
            return true;
        }

        private static bool TryParseQuaternion(string value, out Quaternion result)
        {
            result = Quaternion.identity;
            string[] parts = value.Split(',');
            if (parts.Length != 4) return false;
            if (!TryParseFloat(parts[0], out float x) || !TryParseFloat(parts[1], out float y) ||
                !TryParseFloat(parts[2], out float z) || !TryParseFloat(parts[3], out float w)) return false;
            result = new Quaternion(x, y, z, w);
            return true;
        }

        private static bool TryParseFloat(string value, out float result) =>
            float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);

    }
}
