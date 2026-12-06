using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;
using InventorySnapshot = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.Snapshot;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;
using InventoryDropEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.DropEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private const float EligibleWgoCacheTtlSeconds = 5f;
        private static readonly List<WorldGameObject> EligibleWgoCache =
            new List<WorldGameObject>();
        private static readonly Dictionary<Item, WorldGameObject> ItemOwnerCache =
            new Dictionary<Item, WorldGameObject>(ReferenceComparer<Item>.Instance);
        private static float _eligibleWgoCacheBuildTime = -1000f;
        private static WGORegistry eligibleWgoCacheRegistry;
        private static List<WorldGameObject> eligibleWgoCacheRegistrySnapshot;
        private static long eligibleWgoCacheRegistryRevision = long.MinValue;

        // EG: bound by the world sync (SpawnSync) while it runs; null means no container is held.
        private static Func<long, bool> zoneTakeHeldProbe;

        internal static void BindZoneTakeHeldProbe(Func<long, bool> probe) => zoneTakeHeldProbe = probe;

        private sealed class SnapshotCaptureProof
        {
            internal WGORegistry Registry;
            internal List<WorldGameObject> RegistrySnapshot;
            internal long RegistryRevision;
            internal bool RegistrySnapshotCaptured;
            internal bool CaptureStarted;
            internal bool CaptureComplete;
            internal bool Invalid;
            internal ulong LocalSteamId;
            internal bool CombatSyncCaptured;
            internal CombatSync CombatSync;
            internal readonly List<SnapshotWgoCapturePin> WgoTargets =
                new List<SnapshotWgoCapturePin>();
            internal readonly Dictionary<WorldGameObject, SnapshotWgoCapturePin>
                WgoTargetByReference = new Dictionary<WorldGameObject,
                    SnapshotWgoCapturePin>(SnapshotWgoReferenceComparer.Instance);
            internal bool DropListCaptured;
            internal DropsList DropList;
            internal List<DropResGameObject> DropObjects;
            internal SnapshotDropCapturePin[] DropRows;

            internal void SetRegistrySnapshot(
                WGORegistry registry,
                List<WorldGameObject> snapshot,
                long revision)
            {
                if (RegistrySnapshotCaptured)
                {
                    if (!ReferenceEquals(Registry, registry) ||
                        !ReferenceEquals(RegistrySnapshot, snapshot) ||
                        RegistryRevision != revision)
                        Invalid = true;
                    return;
                }
                Registry = registry;
                RegistrySnapshot = snapshot;
                RegistryRevision = revision;
                RegistrySnapshotCaptured = true;
                if (registry != null &&
                    (!ReferenceEquals(WGORegistry.Instance, registry) ||
                     !registry.IsCurrentRevision(revision) ||
                     !registry.IsCurrentSnapshot(snapshot)))
                    Invalid = true;
            }
        }

        private sealed class SnapshotWgoReferenceComparer :
            IEqualityComparer<WorldGameObject>
        {
            internal static readonly SnapshotWgoReferenceComparer Instance =
                new SnapshotWgoReferenceComparer();

            public bool Equals(WorldGameObject left, WorldGameObject right) =>
                ReferenceEquals(left, right);

            public int GetHashCode(WorldGameObject value) =>
                ReferenceEquals(value, null) ? 0 : RuntimeHelpers.GetHashCode(value);
        }

        private sealed class SnapshotWgoCapturePin
        {
            internal WorldGameObject Target;
            internal long UniqueId;
            internal string ObjId;
            internal string CustomTag;
            internal bool IsRemoved;
            internal bool IsPlayer;
            internal bool IsLocalPlayerInventory;
            internal Item Data;
            internal List<Item> Inventory;
            internal List<Item> SecondaryInventory;
            internal bool SelectorIdentityCaptured;
            internal bool SelectorUsesPosition;
            internal string SelectorKey;
            internal Transform SelectorTransform;
            internal Vector3 SelectorPosition;
        }

        private sealed class SnapshotDropCapturePin
        {
            internal DropResGameObject Target;
            internal Transform Transform;
            internal Item Resource;
            internal List<Item> Inventory;
            internal List<Item> SecondaryInventory;
            internal bool IsCollected;
            internal string ZoneId;
            internal Vector3 Position;
            internal bool NetIdCaptured;
            internal string NetId;
        }

        private struct WgoCheapFingerprint
        {
            public string Key;
            public string Fingerprint;
            public WorldGameObject Wgo;
        }

        private static ulong GetLocalSteamId()
        {
            if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true)
            {
                return SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) ? handle.SteamId : 0UL;
            }
            return SteamManager.Initialized ? SteamUser.GetSteamID().m_SteamID : 0UL;
        }

        private static bool IsLocalPlayerWgo(WorldGameObject wgo)
        {
            if (ReferenceEquals(wgo, null))
                return false;
            if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true)
            {
                return SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle _,
                    out WorldGameObject localPlayer,
                    out CharacterHandleFailure _) &&
                    ReferenceEquals(wgo, localPlayer);
            }
            return ReferenceEquals(wgo, MainGame.me?.player);
        }

        private static string BuildDropFingerprint(InventoryDropEntry entry) =>
            string.Format("{0}|{1:F1}|{2:F1}|{3}|{4}",
                entry.ItemJson ?? string.Empty,
                entry.Position.X,
                entry.Position.Y,
                entry.ZoneId ?? string.Empty,
                entry.NetId ?? string.Empty);

        private static string BuildDropsFingerprint(List<InventoryDropEntry> drops)
        {
            if (drops == null)
                return string.Empty;
            var builder = new StringBuilder(drops.Count * 64);
            for (int i = 0; i < drops.Count; i++)
                builder.Append(drops[i].Fingerprint).Append('\n');
            return builder.ToString();
        }

        private InventorySnapshot CaptureOutgoingSnapshot(
            bool fullSnapshot,
            bool localIsHost,
            Func<bool> isCurrent,
            ISet<string> extraDirtyWgoKeys,
            SnapshotCaptureProof captureProof)
        {
            return CaptureSnapshot(
                fullSnapshot,
                isCurrent,
                extraDirtyWgoKeys,
                captureProof,
                wgo => IsOutgoingSnapshotWgoEligible(
                    wgo, localIsHost, isCurrent));
        }

        private bool IsOutgoingSnapshotWgoEligible(
            WorldGameObject wgo,
            bool localIsHost,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent))
                return false;
            if (localIsHost)
                return true;

            string key = wgo != null && wgo.unique_id > 0L
                ? "u:" + wgo.unique_id
                : null;
            ulong pendingGeneration = 0UL;
            bool hadPendingGeneration = !string.IsNullOrEmpty(key) &&
                locallyMutatedWgoKeys.Contains(key) &&
                locallyMutatedWgoKeyGenerations.TryGetValue(
                    key, out pendingGeneration);
            OrdinaryChestTargetClassification classification =
                ClassifyHostOwnedOrdinaryCampaignChestTarget(
                    wgo, isCurrent,
                    out NativeWgoIdResolver.Binding targetBinding);
            if (classification ==
                    OrdinaryChestTargetClassification.HostOwnedOrdinaryChest &&
                hadPendingGeneration && IsCurrentOrUnscoped(isCurrent) &&
                NativeWgoIdResolver.IsCurrentTarget(targetBinding, wgo) &&
                IsCurrentOrUnscoped(isCurrent) &&
                locallyMutatedWgoKeyGenerations.TryGetValue(
                    key, out ulong currentGeneration) &&
                currentGeneration == pendingGeneration)
            {
                // A queued v2 dirty key for a host-owned chest can never be
                // serialized as a guest proposal. Retire only the exact dirty
                // generation classified against this current native chest;
                // preserve a same-key reentrant edit for its own retry path.
                locallyMutatedWgoKeys.Remove(key);
                locallyMutatedWgoKeyGenerations.Remove(key);
            }
            // Uncertainty is fail-closed for guest publication: a chest whose
            // exact native lifetime cannot be established must not become a
            // v2 writer merely because an identity callback raced the capture.
            return IsCurrentOrUnscoped(isCurrent) &&
                classification == OrdinaryChestTargetClassification.NotOrdinaryChest;
        }

        private enum OrdinaryChestTargetClassification
        {
            NotOrdinaryChest,
            HostOwnedOrdinaryChest,
            Uncertain
        }

        private static OrdinaryChestTargetClassification
            ClassifyHostOwnedOrdinaryCampaignChestTarget(
            WorldGameObject target,
            Func<bool> isCurrent,
            out NativeWgoIdResolver.Binding targetBinding)
        {
            targetBinding = default(NativeWgoIdResolver.Binding);
            bool Current() => IsCurrentOrUnscoped(isCurrent);
            if (!Current())
                return OrdinaryChestTargetClassification.Uncertain;
            if (target == null || target.data == null || target.is_removed ||
                target.is_player)
                return OrdinaryChestTargetClassification.NotOrdinaryChest;

            Transform transform = target.transform;
            Item data = target.data;
            long uniqueId = target.unique_id;
            string objId = target.obj_id ?? string.Empty;
            string customTag = target.custom_tag ?? string.Empty;
            ObjectDefinition definition = target.obj_def;
            if (uniqueId <= 0L || definition == null ||
                definition.interaction_type != ObjectDefinition.InteractionType.Chest)
                return OrdinaryChestTargetClassification.NotOrdinaryChest;

            // IsDisabled() is a scene-activity predicate, not ownership
            // evidence. Saved ordinary chests remain host-owned while their
            // GDPoint is inactive. Capture a native incarnation before any
            // callback-capable special-lane checks and fail closed if it moves.
            if (!NativeWgoIdResolver.TryBindCurrentTarget(
                    target, out NativeWgoIdResolver.Binding boundTarget) ||
                !Current())
                return OrdinaryChestTargetClassification.Uncertain;
            targetBinding = boundTarget;

            bool TargetPinCurrent() => Current() &&
                ReferenceEquals(target.transform, transform) &&
                ReferenceEquals(target.data, data) && target.unique_id == uniqueId &&
                string.Equals(target.obj_id ?? string.Empty, objId,
                    StringComparison.Ordinal) &&
                string.Equals(target.custom_tag ?? string.Empty, customTag,
                    StringComparison.Ordinal) &&
                ReferenceEquals(target.obj_def, definition) &&
                NativeWgoIdResolver.IsCurrentTarget(boundTarget, target);

            if (!TargetPinCurrent())
                return OrdinaryChestTargetClassification.Uncertain;
            PlayerComponent player = target.GetComponent<PlayerComponent>();
            if (!TargetPinCurrent())
                return OrdinaryChestTargetClassification.Uncertain;
            if (player != null)
                return OrdinaryChestTargetClassification.NotOrdinaryChest;
            bool transientPreview = SpawnSync.IsTransientBuildingPreview(target);
            if (!TargetPinCurrent())
                return OrdinaryChestTargetClassification.Uncertain;
            if (transientPreview)
                return OrdinaryChestTargetClassification.NotOrdinaryChest;

            string floorKey = DungeonFloorChestCopies.KeyOfChest(target);
            if (!TargetPinCurrent())
                return OrdinaryChestTargetClassification.Uncertain;
            if (!string.IsNullOrEmpty(floorKey))
                return OrdinaryChestTargetClassification.NotOrdinaryChest;
            bool starterContainer =
                QuestSideEffectSync.IsHostOwnedStarterContainer(target);
            if (!TargetPinCurrent())
                return OrdinaryChestTargetClassification.Uncertain;
            if (starterContainer)
                return OrdinaryChestTargetClassification.NotOrdinaryChest;
            bool personalRewardSource =
                QuestSideEffectSync.IsUnclaimedPersonalRewardSource(target);
            if (!TargetPinCurrent())
                return OrdinaryChestTargetClassification.Uncertain;
            return personalRewardSource
                ? OrdinaryChestTargetClassification.NotOrdinaryChest
                : OrdinaryChestTargetClassification.HostOwnedOrdinaryChest;
        }

        private bool RetirePendingHostOwnedOrdinaryChestDirtyKeys()
        {
            if (locallyMutatedWgoKeys.Count == 0)
                return false;

            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null ||
                !transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session) ||
                session == null)
                return false;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            object worldRoot = game?.world_root;
            if (online == null || !online.IsOnlineCoopEnabled || online.IsHost ||
                game == null || save == null ||
                !SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle localHandle,
                    out CharacterHandleFailure _) ||
                !SteamIdCharacterResolver.TryCapture(
                    localHandle,
                    out CharacterHandleContinuation continuation,
                    out CharacterHandleFailure _))
                return false;

            ulong characterSessionGeneration =
                SteamIdCharacterResolver.SessionGeneration;
            if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    localHandle, out WorldGameObject localActor,
                    out CharacterHandleFailure _) || localActor == null)
                return false;

            bool Current()
            {
                if (!ReferenceEquals(online, OnlineCoopManager.Instance) ||
                    !online.IsOnlineCoopEnabled || online.IsHost ||
                    !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                    !ReferenceEquals(game, MainGame.me) ||
                    !ReferenceEquals(save, game.save) ||
                    !ReferenceEquals(worldRoot, game.world_root) ||
                    characterSessionGeneration !=
                        SteamIdCharacterResolver.SessionGeneration)
                    return false;

                if (!transport.TryGetStateReceiverSession(
                        out ActorOperationSessionBinding currentSession) ||
                    !ReferenceEquals(currentSession, session) ||
                    !transport.IsStateReceiverSessionBound(session) ||
                    !SteamIdCharacterResolver.TryResume(
                        continuation,
                        out SteamIdCharacterHandle resumedHandle,
                        out CharacterHandleFailure _) ||
                    !ReferenceEquals(resumedHandle, localHandle) ||
                    !ReferenceEquals(online, OnlineCoopManager.Instance) ||
                    !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                    !ReferenceEquals(game, MainGame.me) ||
                    !ReferenceEquals(save, game.save) ||
                    !ReferenceEquals(worldRoot, game.world_root) ||
                    characterSessionGeneration !=
                        SteamIdCharacterResolver.SessionGeneration)
                    return false;

                if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(
                        localHandle, out WorldGameObject currentActor,
                        out CharacterHandleFailure _) ||
                    !ReferenceEquals(currentActor, localActor) ||
                    !ReferenceEquals(online, OnlineCoopManager.Instance) ||
                    online.IsHost ||
                    !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                    !transport.TryGetStateReceiverSession(
                        out currentSession) ||
                    !ReferenceEquals(currentSession, session) ||
                    !ReferenceEquals(game, MainGame.me) ||
                    !ReferenceEquals(save, game.save) ||
                    !ReferenceEquals(worldRoot, game.world_root) ||
                    characterSessionGeneration !=
                        SteamIdCharacterResolver.SessionGeneration)
                    return false;
                return transport.IsStateReceiverSessionBound(session) &&
                    ReferenceEquals(online, OnlineCoopManager.Instance) &&
                    !online.IsHost &&
                    ReferenceEquals(transport, SteamP2PManager.Instance) &&
                    transport.TryGetStateReceiverSession(
                        out currentSession) &&
                    ReferenceEquals(currentSession, session) &&
                    ReferenceEquals(game, MainGame.me) &&
                    ReferenceEquals(save, game.save) &&
                    ReferenceEquals(worldRoot, game.world_root) &&
                    characterSessionGeneration ==
                        SteamIdCharacterResolver.SessionGeneration;
            }

            if (!Current())
                return false;
            WGORegistry registry = WGORegistry.Instance;
            if (registry == null)
                return false;
            var pending = new List<KeyValuePair<string, ulong>>();
            foreach (string key in locallyMutatedWgoKeys)
                if (locallyMutatedWgoKeyGenerations.TryGetValue(
                        key, out ulong generation))
                    pending.Add(new KeyValuePair<string, ulong>(key, generation));

            bool retiredAny = false;
            for (int i = 0; i < pending.Count; i++)
            {
                if (!Current())
                    return retiredAny;
                KeyValuePair<string, ulong> pair = pending[i];
                if (pair.Key == null || !pair.Key.StartsWith(
                        "u:", StringComparison.Ordinal) ||
                    !long.TryParse(pair.Key.Substring(2), NumberStyles.None,
                        CultureInfo.InvariantCulture, out long uniqueId) ||
                    uniqueId <= 0L ||
                    !registry.TryGet(uniqueId, out WorldGameObject target) ||
                    target == null || !Current())
                    continue;

                OrdinaryChestTargetClassification classification =
                    ClassifyHostOwnedOrdinaryCampaignChestTarget(
                        target, Current,
                        out NativeWgoIdResolver.Binding targetBinding);
                if (classification !=
                        OrdinaryChestTargetClassification.HostOwnedOrdinaryChest ||
                    !Current() ||
                    !NativeWgoIdResolver.IsCurrentTarget(targetBinding, target) ||
                    !Current() ||
                    !registry.TryGet(uniqueId, out WorldGameObject currentTarget) ||
                    !ReferenceEquals(currentTarget, target) || !Current() ||
                    !locallyMutatedWgoKeys.Contains(pair.Key) ||
                    !locallyMutatedWgoKeyGenerations.TryGetValue(
                        pair.Key, out ulong currentGeneration) ||
                    currentGeneration != pair.Value)
                    continue;

                locallyMutatedWgoKeys.Remove(pair.Key);
                locallyMutatedWgoKeyGenerations.Remove(pair.Key);
                retiredAny = true;
            }
            return retiredAny;
        }

        // Implemented by the mod only (InventorySync.MemberSendRules.cs); the
        // boundary harnesses leave it out, so every row keeps the general rule.
        partial void ClassifyExplicitOnlyMemberSend(WorldGameObject wgo, ref bool explicitOnly);

        private bool IsExplicitOnlyMemberSend(WorldGameObject wgo)
        {
            bool explicitOnly = false;
            ClassifyExplicitOnlyMemberSend(wgo, ref explicitOnly);
            return explicitOnly;
        }

        private InventorySnapshot CaptureSnapshot(
            bool fullSnapshot,
            Func<bool> isCurrent = null,
            ISet<string> extraDirtyWgoKeys = null,
            SnapshotCaptureProof captureProof = null,
            Func<WorldGameObject, bool> includeWgo = null,
            Action<SnapshotCaptureProof, List<WorldGameObject>> beforeSerialize = null)
        {
            captureProof = captureProof ?? new SnapshotCaptureProof();
            captureProof.CaptureStarted = true;
            if (!InventorySnapshotV2Codec.EnsureFieldCoverage() ||
                !IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException("Inventory snapshot schema or scope was refused before capture.");
            bool profiling = GraveyardKeeperCoop.Utils.FrameProfiler.Enabled;
            var snapshot = new InventorySnapshot
            {
                Version = PayloadVersion,
                OriginSteamId = GetLocalSteamId(),
                IsFull = fullSnapshot,
                WgoEntries = new List<InventoryWgoEntry>(),
                Drops = new List<InventoryDropEntry>(),
                ToolbarItems = new List<string>()
            };
            captureProof.LocalSteamId = snapshot.OriginSteamId;
            if (profiling)
                snapshot.DiagnosticDirtyEntries = new List<string>(MaxDiagnosticDirtyEntries);

            // Personal inventories and equipped slots are owned by this player.
            // Preserve the protocol fields without publishing them as campaign state.
            snapshot.ToolbarFingerprint = string.Empty;
            snapshot.HasToolbar = false;

            List<WgoCheapFingerprint> cheapFingerprints =
                CaptureCheapWgoFingerprints(isCurrent, captureProof);
            if (!IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException("Captured snapshot scope changed after cheap fingerprints.");
            snapshot.DiagnosticEligibleWgoCount = cheapFingerprints.Count;
            bool isHost = OnlineCoopManager.Instance?.IsHost == true;

            HashSet<WorldGameObject> includedWgoTargets = null;
            if (includeWgo != null)
            {
                includedWgoTargets = new HashSet<WorldGameObject>(
                    SnapshotWgoReferenceComparer.Instance);
                for (int i = 0; i < cheapFingerprints.Count; i++)
                {
                    if (!IsCurrentOrUnscoped(isCurrent))
                        throw new InvalidOperationException("Captured snapshot scope changed before baseline WGO filtering.");
                    WgoCheapFingerprint candidate = cheapFingerprints[i];
                    bool include = includeWgo(candidate.Wgo);
                    if (!IsCurrentOrUnscoped(isCurrent))
                        throw new InvalidOperationException("Captured snapshot scope changed during baseline WGO filtering.");
                    if (include && candidate.Wgo != null)
                        includedWgoTargets.Add(candidate.Wgo);
                }
            }

            if (beforeSerialize != null)
            {
                if (isHost && !CaptureSnapshotDropList(
                        captureProof, DropsList.me, DropsList.me?.drops))
                    throw new InvalidOperationException("Drop targets could not be pinned before baseline serialization.");
                var selectedWgoTargets = new List<WorldGameObject>(
                    includedWgoTargets?.Count ?? cheapFingerprints.Count);
                for (int i = 0; i < cheapFingerprints.Count; i++)
                {
                    WorldGameObject target = cheapFingerprints[i].Wgo;
                    if (target != null &&
                        (includedWgoTargets == null || includedWgoTargets.Contains(target)))
                        selectedWgoTargets.Add(target);
                }
                beforeSerialize(captureProof, selectedWgoTargets);
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException("Captured snapshot scope changed after native content pins.");
            }

            var allWgoFingerprintBuilder = new StringBuilder(cheapFingerprints.Count * 48);
            for (int i = 0; i < cheapFingerprints.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException("Captured snapshot scope changed before fingerprint aggregation.");
                WgoCheapFingerprint cheap = cheapFingerprints[i];
                allWgoFingerprintBuilder.Append(cheap.Key).Append('=').Append(cheap.Fingerprint).Append('\n');
            }

            for (int i = 0; i < cheapFingerprints.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException("Captured snapshot scope changed before WGO serialization.");
                WgoCheapFingerprint cheap = cheapFingerprints[i];
                // EG: a zone container this builder took from is held until the host answers its placement.
                if (cheap.Wgo != null && zoneTakeHeldProbe?.Invoke(cheap.Wgo.unique_id) == true)
                    continue;
                bool hasBaseline = hostBaselineWgoFingerprints.TryGetValue(
                    cheap.Key, out string baselineFingerprint);
                bool explicitlyDirty = locallyMutatedWgoKeys.Contains(cheap.Key) ||
                    (extraDirtyWgoKeys != null && extraDirtyWgoKeys.Contains(cheap.Key));
                bool fingerprintChanged = hasBaseline && baselineFingerprint != cheap.Fingerprint;
                bool changed = fullSnapshot || explicitlyDirty ||
                    (hasBaseline ? fingerprintChanged : isHost);
                if (!changed) continue;
                // A member sends an autopsy table only for its player's own put or
                // take of a body (both marked explicitly). A fingerprint change
                // alone is this game's own simulation, such as the body on it
                // decaying, which the host's game runs too. Sending it made the
                // host install this game's whole table over its own, with this
                // game's craft progress, every few seconds (live 12-04: Zlord's
                // autopsy bar went back to empty).
                if (!isHost && !fullSnapshot && !explicitlyDirty &&
                    IsExplicitOnlyMemberSend(cheap.Wgo))
                    continue;
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException("Captured snapshot scope changed before baseline WGO filtering.");
                if (includedWgoTargets != null)
                {
                    if (!includedWgoTargets.Contains(cheap.Wgo)) continue;
                }
                // P1-02: a container that holds an item whose own secondary list
                // the native item JSON cannot carry is withheld on its own. Its
                // entry is not built and its baseline and dirty state are not
                // touched, so it is retried; every other entry is captured.
                if (cheap.Wgo != null &&
                    HasUnsupportedNestedSecondaryForCampaignWgo(
                        cheap.Wgo, isCurrent))
                {
                    NoteWithheldNestedSecondary(
                        cheap.Key, "container " + (cheap.Wgo.obj_id ?? string.Empty));
                    continue;
                }

                if (profiling)
                {
                    string reason;
                    if (fullSnapshot)
                    {
                        snapshot.DiagnosticFullEntryCount++;
                        reason = "full";
                    }
                    else if (explicitlyDirty)
                    {
                        snapshot.DiagnosticExplicitDirtyCount++;
                        reason = "explicit_dirty";
                    }
                    else if (!hasBaseline)
                    {
                        snapshot.DiagnosticMissingBaselineCount++;
                        reason = "missing_baseline";
                    }
                    else
                    {
                        snapshot.DiagnosticFingerprintChangedCount++;
                        reason = "fingerprint_changed";
                    }

                    if (snapshot.DiagnosticDirtyEntries.Count < MaxDiagnosticDirtyEntries)
                        snapshot.DiagnosticDirtyEntries.Add(DescribeWgoDiagnostic(
                            cheap, reason, hasBaseline ? baselineFingerprint : null));
                }

                InventoryWgoEntry entry = BuildWgoEntry(
                    cheap.Wgo, isCurrent, cheap.Fingerprint, captureProof);
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException("Captured snapshot scope changed after WGO serialization.");
                if (!string.IsNullOrEmpty(entry.Key))
                    snapshot.WgoEntries.Add(entry);
            }

            // Only the host publishes the canonical campaign drop list.
            if (isHost)
            {
                snapshot.Drops = CaptureDrops(isCurrent, captureProof);
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException("Captured snapshot scope changed after drop serialization.");
                snapshot.DropsFingerprint = BuildDropsFingerprint(snapshot.Drops);
                snapshot.HasDrops = fullSnapshot ||
                    snapshot.DropsFingerprint != hostBaselineDropsFingerprint;
                if (profiling && snapshot.HasDrops)
                    snapshot.DiagnosticDropsChange = DescribeFingerprintDifference(
                        hostBaselineDropsFingerprint, snapshot.DropsFingerprint);
            }
            else
            {
                snapshot.Drops = new List<InventoryDropEntry>();
                snapshot.DropsFingerprint = hostBaselineDropsFingerprint;
                snapshot.HasDrops = false;
            }

            snapshot.Fingerprint = snapshot.IsFull + "\nTB:" + snapshot.ToolbarFingerprint +
                "\nWGO:\n" + allWgoFingerprintBuilder + "\nDROPS:" + snapshot.DropsFingerprint;
            snapshot.HasChanges = fullSnapshot || snapshot.WgoEntries.Count > 0 || snapshot.HasDrops;
            if (!snapshot.HasToolbar) snapshot.ToolbarItems.Clear();
            if (!snapshot.HasDrops) snapshot.Drops.Clear();

            captureProof.CaptureComplete = true;
            if (!IsCurrentOrUnscoped(isCurrent) ||
                !IsSnapshotCaptureProofPassiveCurrent(captureProof))
                throw new InvalidOperationException("Captured snapshot targets changed before capture completion.");
            return snapshot;
        }

        private static bool IsSnapshotCaptureProofPassiveCurrent(SnapshotCaptureProof proof)
        {
            if (!IsSnapshotCaptureProofRegistryCurrent(proof))
                return false;

            for (int i = 0; i < proof.WgoTargets.Count; i++)
                if ((proof.CaptureComplete &&
                     !proof.WgoTargets[i].SelectorIdentityCaptured) ||
                    !IsSnapshotWgoCapturePinPassiveCurrent(
                        proof.Registry, proof.WgoTargets[i]))
                    return false;

            if (!proof.DropListCaptured) return true;
            if (!ReferenceEquals(DropsList.me, proof.DropList)) return false;
            if (proof.CombatSyncCaptured &&
                !ReferenceEquals(CombatSync.Instance, proof.CombatSync))
                return false;
            if (ReferenceEquals(proof.DropList, null))
                return proof.DropObjects == null &&
                    (proof.DropRows == null || proof.DropRows.Length == 0);
            if (!ReferenceEquals(proof.DropList.drops, proof.DropObjects) ||
                proof.DropObjects == null || proof.DropRows == null ||
                proof.DropObjects.Count != proof.DropRows.Length)
                return false;
            for (int i = 0; i < proof.DropRows.Length; i++)
            {
                SnapshotDropCapturePin pin = proof.DropRows[i];
                DropResGameObject current = proof.DropObjects[i];
                if (!ReferenceEquals(current, pin?.Target)) return false;
                if (pin == null || ReferenceEquals(pin.Target, null)) continue;
                if (!ReferenceEquals(pin.Target.res, pin.Resource) ||
                    !ReferenceEquals(pin.Target.transform, pin.Transform) ||
                    (!ReferenceEquals(pin.Transform, null) &&
                     !SameExactVector3Bits(
                        pin.Transform.position, pin.Position)) ||
                    pin.Target.is_collected != pin.IsCollected ||
                    !string.Equals(pin.Target.zone_id ?? string.Empty,
                        pin.ZoneId ?? string.Empty, StringComparison.Ordinal) ||
                    !ReferenceEquals(pin.Resource?.inventory, pin.Inventory) ||
                    !ReferenceEquals(pin.Resource?.secondary_inventory,
                        pin.SecondaryInventory) ||
                    (pin.NetIdCaptured &&
                     (proof.CombatSync == null ||
                      !proof.CombatSync.IsSnapshotDropRegistrationCurrent(
                          pin.Target, pin.NetId))))
                    return false;
            }
            return true;
        }

        private static bool IsSnapshotCaptureProofCurrentForPhase(
            SnapshotCaptureProof proof) => proof != null && proof.CaptureComplete
                ? IsSnapshotCaptureProofPassiveCurrent(proof)
                : IsSnapshotCaptureProofRegistryCurrent(proof);

        private static bool SameExactVector3Bits(Vector3 left, Vector3 right) =>
            SameFloatBits(left.x, right.x) &&
            SameFloatBits(left.y, right.y) &&
            SameFloatBits(left.z, right.z);

        private static bool SameFloatBits(float left, float right) =>
            BitConverter.ToInt32(BitConverter.GetBytes(left), 0) ==
            BitConverter.ToInt32(BitConverter.GetBytes(right), 0);

        private static bool IsSnapshotCaptureProofRegistryCurrent(
            SnapshotCaptureProof proof)
        {
            if (proof == null || proof.Invalid) return false;
            if (!proof.CaptureStarted) return true;
            if (!proof.RegistrySnapshotCaptured)
                return !proof.CaptureComplete;
            if (proof.Registry == null)
                return !proof.CaptureComplete && proof.WgoTargets.Count == 0;
            return ReferenceEquals(WGORegistry.Instance, proof.Registry) &&
                proof.Registry.Revision == proof.RegistryRevision &&
                proof.Registry.IsCurrentRevision(proof.RegistryRevision) &&
                proof.Registry.IsCurrentSnapshot(proof.RegistrySnapshot);
        }

        private static bool IsSnapshotWgoCapturePinPassiveCurrent(
            WGORegistry registry,
            SnapshotWgoCapturePin pin)
        {
            if (registry == null || pin == null ||
                !registry.IsCurrentRegistration(pin.Target, pin.UniqueId))
                return false;
            WorldGameObject target = pin.Target;
            return target.unique_id == pin.UniqueId &&
                string.Equals(target.obj_id ?? string.Empty, pin.ObjId,
                    StringComparison.Ordinal) &&
                string.Equals(target.custom_tag ?? string.Empty, pin.CustomTag,
                    StringComparison.Ordinal) &&
                target.is_removed == pin.IsRemoved &&
                target.is_player == pin.IsPlayer &&
                ReferenceEquals(target.data, pin.Data) &&
                ReferenceEquals(pin.Data?.inventory, pin.Inventory) &&
                ReferenceEquals(pin.Data?.secondary_inventory, pin.SecondaryInventory) &&
                IsSnapshotWgoSelectorIdentityPassiveCurrent(target, pin);
        }

        private static bool IsSnapshotWgoSelectorIdentityPassiveCurrent(
            WorldGameObject target,
            SnapshotWgoCapturePin pin)
        {
            if (ReferenceEquals(target, null) || pin == null ||
                !pin.SelectorIdentityCaptured)
                return pin != null && !pin.SelectorIdentityCaptured;

            Vector3 position = default;
            if (pin.SelectorUsesPosition)
            {
                Transform currentTransform = target.transform;
                if (!ReferenceEquals(currentTransform, pin.SelectorTransform) ||
                    ReferenceEquals(currentTransform, null) ||
                    !SameExactVector3Bits(
                        currentTransform.position, pin.SelectorPosition))
                    return false;
                position = pin.SelectorPosition;
            }

            string currentKey = BuildWgoKey(
                pin.IsLocalPlayerInventory,
                pin.UniqueId,
                pin.ObjId,
                pin.CustomTag,
                position);
            return string.Equals(currentKey, pin.SelectorKey, StringComparison.Ordinal);
        }

        private static SnapshotWgoCapturePin CaptureSnapshotWgoTarget(
            SnapshotCaptureProof proof,
            WorldGameObject target)
        {
            if (proof == null) return null;
            if (!proof.RegistrySnapshotCaptured || proof.Registry == null ||
                !IsSnapshotCaptureProofRegistryCurrent(proof) ||
                ReferenceEquals(target, null))
            {
                proof.Invalid = true;
                return null;
            }
            if (proof.WgoTargetByReference.TryGetValue(
                    target, out SnapshotWgoCapturePin existing))
            {
                return IsSnapshotWgoCapturePinPassiveCurrent(proof.Registry, existing)
                    ? existing
                    : InvalidateSnapshotCaptureProof(proof);
            }

            var pin = new SnapshotWgoCapturePin
            {
                Target = target,
                UniqueId = target.unique_id,
                ObjId = target.obj_id ?? string.Empty,
                CustomTag = target.custom_tag ?? string.Empty,
                IsRemoved = target.is_removed,
                IsPlayer = target.is_player,
                Data = target.data,
                Inventory = target.data?.inventory,
                SecondaryInventory = target.data?.secondary_inventory
            };
            if (!IsSnapshotWgoCapturePinPassiveCurrent(proof.Registry, pin))
                return InvalidateSnapshotCaptureProof(proof);
            proof.WgoTargets.Add(pin);
            proof.WgoTargetByReference.Add(target, pin);
            return pin;
        }

        private static SnapshotWgoCapturePin InvalidateSnapshotCaptureProof(
            SnapshotCaptureProof proof)
        {
            if (proof != null) proof.Invalid = true;
            return null;
        }

        private static bool CaptureSnapshotDropList(
            SnapshotCaptureProof proof,
            DropsList list,
            List<DropResGameObject> drops)
        {
            if (proof == null) return true;
            proof.DropListCaptured = true;
            proof.DropList = list;
            proof.DropObjects = drops;
            if (drops == null)
            {
                proof.DropRows = Array.Empty<SnapshotDropCapturePin>();
                return ReferenceEquals(DropsList.me, list) && ReferenceEquals(list, null);
            }

            var rows = new SnapshotDropCapturePin[drops.Count];
            for (int i = 0; i < drops.Count; i++)
            {
                DropResGameObject drop = drops[i];
                Item resource = ReferenceEquals(drop, null) ? null : drop.res;
                Transform transform = ReferenceEquals(drop, null) ? null : drop.transform;
                Vector3 position = ReferenceEquals(drop, null)
                    ? default
                    : transform == null ? default : transform.position;
                rows[i] = new SnapshotDropCapturePin
                {
                    Target = drop,
                    Transform = transform,
                    Resource = resource,
                    Inventory = resource?.inventory,
                    SecondaryInventory = resource?.secondary_inventory,
                    IsCollected = !ReferenceEquals(drop, null) && drop.is_collected,
                    ZoneId = ReferenceEquals(drop, null) ? string.Empty : drop.zone_id ?? string.Empty,
                    Position = position
                };
            }
            proof.DropRows = rows;
            return IsSnapshotCaptureProofPassiveCurrent(proof);
        }

        private static bool IsSnapshotDropCapturePinPassiveCurrent(
            SnapshotCaptureProof proof,
            SnapshotDropCapturePin pin,
            int index)
        {
            if (proof == null) return true;
            if (!IsSnapshotCaptureProofRegistryCurrent(proof) ||
                !proof.DropListCaptured || !ReferenceEquals(DropsList.me, proof.DropList))
                return false;
            if (ReferenceEquals(proof.DropList, null))
                return ReferenceEquals(pin, null) &&
                    ReferenceEquals(proof.DropObjects, null) && index == -1;
            if (!ReferenceEquals(proof.DropList.drops, proof.DropObjects) ||
                proof.DropObjects == null || proof.DropRows == null ||
                proof.DropObjects.Count != proof.DropRows.Length ||
                index < 0 || index >= proof.DropRows.Length ||
                !ReferenceEquals(proof.DropRows[index], pin) ||
                !ReferenceEquals(proof.DropObjects[index], pin?.Target))
                return false;
            if (pin == null || ReferenceEquals(pin.Target, null)) return true;
            return ReferenceEquals(pin.Target.res, pin.Resource) &&
                ReferenceEquals(pin.Target.transform, pin.Transform) &&
                (ReferenceEquals(pin.Transform, null) ||
                 SameExactVector3Bits(pin.Transform.position, pin.Position)) &&
                pin.Target.is_collected == pin.IsCollected &&
                string.Equals(pin.Target.zone_id ?? string.Empty,
                    pin.ZoneId ?? string.Empty, StringComparison.Ordinal) &&
                ReferenceEquals(pin.Resource?.inventory, pin.Inventory) &&
                ReferenceEquals(pin.Resource?.secondary_inventory,
                    pin.SecondaryInventory) &&
                (!pin.NetIdCaptured ||
                 (IsValidSnapshotDropNetId(pin.NetId) &&
                  proof.CombatSync != null &&
                  ReferenceEquals(CombatSync.Instance, proof.CombatSync) &&
                  proof.CombatSync.IsSnapshotDropRegistrationCurrent(
                      pin.Target, pin.NetId)));
        }

        private static bool IsValidSnapshotDropNetId(string netId) =>
            CombatSync.IsValidDropNetId(netId);

        private static List<WgoCheapFingerprint> CaptureCheapWgoFingerprints(
            Func<bool> isCurrent = null,
            SnapshotCaptureProof captureProof = null)
        {
            var entries = new List<WgoCheapFingerprint>();
            if (!IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException("Captured snapshot scope changed before WGO scan.");

            WGORegistry registry = WGORegistry.Instance;
            long currentRevision = registry?.Revision ?? long.MinValue;
            bool cacheCurrent = registry != null &&
                ReferenceEquals(registry, eligibleWgoCacheRegistry) &&
                currentRevision == eligibleWgoCacheRegistryRevision &&
                registry.IsCurrentRevision(currentRevision) &&
                registry.IsCurrentSnapshot(eligibleWgoCacheRegistrySnapshot);
            bool rebuild = !cacheCurrent ||
                Time.realtimeSinceStartup - _eligibleWgoCacheBuildTime >= EligibleWgoCacheTtlSeconds;
            List<WorldGameObject> worldObjects = eligibleWgoCacheRegistrySnapshot;
            if (rebuild)
            {
                EligibleWgoCache.Clear();
                ItemOwnerCache.Clear();
                worldObjects = registry?.SnapshotAll() ?? MainGame.me?.GetListOfWorldObjects();
                if (registry != null)
                {
                    if (!ReferenceEquals(WGORegistry.Instance, registry) ||
                        !registry.IsCurrentSnapshot(worldObjects))
                        throw new InvalidOperationException("WGO registry changed before snapshot capture.");
                    currentRevision = registry.Revision;
                }
                if (worldObjects != null)
                {
                    // This scan only reads every world object, and the check
                    // after the loop guards its result, so the scope is checked
                    // every 256 objects rather than per object (the scan covers
                    // thousands of objects).
                    for (int i = 0; i < worldObjects.Count; i++)
                    {
                        if ((i & 255) == 0 && !IsCurrentOrUnscoped(isCurrent))
                            throw new InvalidOperationException("Captured snapshot scope changed during WGO cache build.");
                        WorldGameObject wgo = worldObjects[i];
                        if (ShouldSyncWgo(wgo)) EligibleWgoCache.Add(wgo);
                    }
                }
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException("Captured snapshot scope changed after WGO cache build.");
                _eligibleWgoCacheBuildTime = Time.realtimeSinceStartup;
                eligibleWgoCacheRegistry = registry;
                eligibleWgoCacheRegistrySnapshot = worldObjects;
                eligibleWgoCacheRegistryRevision = currentRevision;
            }

            captureProof?.SetRegistrySnapshot(
                registry, worldObjects, currentRevision);
            if (captureProof != null &&
                !IsSnapshotCaptureProofPassiveCurrent(captureProof))
                throw new InvalidOperationException("WGO registry changed before snapshot fingerprint scan.");

            for (int i = 0; i < EligibleWgoCache.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException("Captured snapshot scope changed during WGO fingerprint scan.");
                WorldGameObject wgo = EligibleWgoCache[i];
                if (!ShouldSyncWgo(wgo))
                {
                    EligibleWgoCache.RemoveAt(i);
                    i--;
                    continue;
                }
                AppendCheapFingerprint(entries, wgo, captureProof);
                if (!IsCurrentOrUnscoped(isCurrent))
                    throw new InvalidOperationException("Captured snapshot scope changed after WGO fingerprint read.");
            }

            entries.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            if (!IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException("Captured snapshot scope changed after WGO fingerprint scan.");
            return entries;
        }

        private static void AppendCheapFingerprint(
            List<WgoCheapFingerprint> entries,
            WorldGameObject wgo,
            SnapshotCaptureProof captureProof = null)
        {
            if (!ShouldSyncWgo(wgo)) return;
            SnapshotWgoCapturePin pin = CaptureSnapshotWgoTarget(captureProof, wgo);
            bool isLocalPlayerInventory = IsLocalPlayerWgo(wgo);
            Transform selectorTransform = wgo.transform;
            Vector3 selectorPosition = selectorTransform.position;
            string key = BuildWgoKey(isLocalPlayerInventory, wgo.unique_id,
                wgo.obj_id, wgo.custom_tag, selectorPosition);
            if (string.IsNullOrEmpty(key)) return;
            if (pin != null)
            {
                bool usesPosition = !isLocalPlayerInventory &&
                    pin.UniqueId <= 0L && string.IsNullOrEmpty(pin.CustomTag);
                if (pin.SelectorIdentityCaptured)
                {
                    if (pin.SelectorUsesPosition != usesPosition ||
                        !string.Equals(pin.SelectorKey, key, StringComparison.Ordinal) ||
                        (usesPosition &&
                         (!ReferenceEquals(pin.SelectorTransform, selectorTransform) ||
                          pin.SelectorPosition != selectorPosition)))
                        InvalidateSnapshotCaptureProof(captureProof);
                }
                else
                {
                    pin.SelectorIdentityCaptured = true;
                    pin.IsLocalPlayerInventory = isLocalPlayerInventory;
                    pin.SelectorUsesPosition = usesPosition;
                    pin.SelectorKey = key;
                    pin.SelectorTransform = usesPosition ? selectorTransform : null;
                    pin.SelectorPosition = usesPosition ? selectorPosition : default;
                }
            }
            string fingerprint = BuildCheapWgoFingerprint(wgo, isLocalPlayerInventory);
            if (captureProof != null &&
                (!IsSnapshotWgoCapturePinPassiveCurrent(captureProof.Registry, pin) ||
                 captureProof.Invalid))
                InvalidateSnapshotCaptureProof(captureProof);
            IndexItemOwner(wgo?.data, wgo, 0);
            entries.Add(new WgoCheapFingerprint
            {
                Key = key,
                Fingerprint = fingerprint,
                Wgo = wgo
            });
        }

        private static InventoryWgoEntry BuildWgoEntry(
            WorldGameObject wgo,
            Func<bool> isCurrent = null,
            string expectedFingerprint = null,
            SnapshotCaptureProof captureProof = null)
        {
            if (ReferenceEquals(wgo, null) || !IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException("Captured snapshot scope changed before WGO entry capture.");
            SnapshotWgoCapturePin pin = CaptureSnapshotWgoTarget(captureProof, wgo);
            if (captureProof != null && pin == null)
                throw new InvalidOperationException("WGO target could not be pinned to the captured registry.");
            Transform capturedTransform = wgo.transform;
            Vector3 capturedPosition = capturedTransform.position;
            long capturedUniqueId = wgo.unique_id;
            string capturedObjId = wgo.obj_id ?? string.Empty;
            string capturedCustomTag = wgo.custom_tag ?? string.Empty;
            Item capturedData = wgo.data;
            List<Item> capturedInventory = capturedData?.inventory;
            List<Item> capturedSecondaryInventory = capturedData?.secondary_inventory;
            bool isLocalPlayerInventory = IsLocalPlayerWgo(wgo);
            bool IsCapturedWgoCurrent()
            {
                return IsCurrentOrUnscoped(isCurrent) &&
                    (captureProof == null ||
                     IsSnapshotCaptureProofRegistryCurrent(captureProof)) &&
                    wgo.unique_id == capturedUniqueId &&
                    string.Equals(wgo.obj_id ?? string.Empty, capturedObjId,
                        StringComparison.Ordinal) &&
                    string.Equals(wgo.custom_tag ?? string.Empty, capturedCustomTag,
                        StringComparison.Ordinal) &&
                    ReferenceEquals(wgo.data, capturedData) &&
                    ReferenceEquals(capturedData?.inventory, capturedInventory) &&
                    ReferenceEquals(capturedData?.secondary_inventory,
                        capturedSecondaryInventory) &&
                    (pin == null || IsSnapshotWgoCapturePinPassiveCurrent(
                        captureProof.Registry, pin));
            }

            if (!IsCapturedWgoCurrent())
                throw new InvalidOperationException("Captured WGO changed before item serialization.");
            var entry = new InventoryWgoEntry
            {
                IsLocalPlayerInventory = isLocalPlayerInventory,
                UniqueId = capturedUniqueId,
                ObjId = capturedObjId,
                CustomTag = capturedCustomTag,
                Position = ToWireVector3(capturedPosition),
                ItemJson = SerializeCampaignChestAwareWgoRoot(
                    wgo, capturedData, isLocalPlayerInventory,
                    IsCapturedWgoCurrent),
                SecondaryItemJsons = SerializeCampaignChestAwareWgoSecondary(
                    wgo, capturedSecondaryInventory, isLocalPlayerInventory,
                    IsCapturedWgoCurrent),
                Key = BuildWgoKey(isLocalPlayerInventory, capturedUniqueId,
                    capturedObjId, capturedCustomTag, capturedPosition)
            };
            entry.Fingerprint = BuildCheapWgoFingerprint(wgo, isLocalPlayerInventory);
            if (!IsCapturedWgoCurrent() || (expectedFingerprint != null &&
                !string.Equals(entry.Fingerprint, expectedFingerprint,
                    StringComparison.Ordinal)) ||
                (pin != null && !string.Equals(entry.Key, pin.SelectorKey,
                    StringComparison.Ordinal)))
                throw new InvalidOperationException("Captured snapshot scope changed after WGO entry capture.");
            return entry;
        }

        private static List<InventoryDropEntry> CaptureDrops(
            Func<bool> isCurrent = null,
            SnapshotCaptureProof captureProof = null)
        {
            var result = new List<InventoryDropEntry>();
            if (!IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException("Captured receive scope changed before drop capture.");
            DropsList list = DropsList.me;
            List<DropResGameObject> drops = list?.drops;
            if (!CaptureSnapshotDropList(captureProof, list, drops))
                throw new InvalidOperationException("Drop list could not be pinned for snapshot capture.");
            if (drops == null) return result;

            SnapshotDropCapturePin[] pins = captureProof?.DropRows;
            for (int i = 0; i < drops.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent) ||
                    (captureProof != null &&
                     !IsSnapshotCaptureProofRegistryCurrent(captureProof)))
                    throw new InvalidOperationException("Captured snapshot scope changed during drop capture.");
                DropResGameObject drop = drops[i];
                if (ReferenceEquals(drop, null) || drop.is_collected ||
                    drop.res == null || drop.res.IsEmpty())
                    continue;

                SnapshotDropCapturePin pin = pins == null ? null : pins[i];
                Item capturedResource = pin != null ? pin.Resource : drop.res;
                List<Item> capturedInventory = pin != null
                    ? pin.Inventory
                    : capturedResource?.inventory;
                List<Item> capturedSecondary = pin != null
                    ? pin.SecondaryInventory
                    : capturedResource?.secondary_inventory;
                CombatSync combat = CombatSync.Instance;
                if (captureProof != null)
                {
                    if (!captureProof.CombatSyncCaptured)
                    {
                        captureProof.CombatSync = combat;
                        captureProof.CombatSyncCaptured = true;
                    }
                    else if (!ReferenceEquals(captureProof.CombatSync, combat))
                    {
                        throw new InvalidOperationException("CombatSync changed during drop snapshot capture.");
                    }
                }
                if (combat == null)
                    throw new InvalidOperationException("CombatSync is unavailable for drop snapshot identity.");
                // Floor drops have their own floor-keyed baseline/replay lane; never allocate a world snapshot id or
                // serialize them into the campaign-wide drop table.
                if (!FloorDropWorldRoutePolicy.MayUseWorldSnapshotRoute(combat.IsFloorOwnedDrop(drop)))
                    continue;
                // P1-02: a world drop holding an item whose own secondary list the
                // native item JSON cannot carry is withheld on its own: no id is
                // allocated for it and no entry is built.
                if (NativeItemStateBoundary.HasNestedSecondary(capturedResource, false))
                {
                    NoteWithheldNestedSecondary(
                        "drop:" + (capturedResource?.id ?? string.Empty) + "@" +
                        drop.transform.position.x.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + "," +
                        drop.transform.position.z.ToString("F1", System.Globalization.CultureInfo.InvariantCulture),
                        "world drop " + (capturedResource?.id ?? string.Empty));
                    continue;
                }
                bool IsCapturedDropCurrent() => IsCurrentOrUnscoped(isCurrent) &&
                    (captureProof == null ||
                     IsSnapshotDropCapturePinPassiveCurrent(
                         captureProof, pin, i)) &&
                    (captureProof == null ||
                     ReferenceEquals(CombatSync.Instance, captureProof.CombatSync)) &&
                    ReferenceEquals(drop.res, capturedResource) &&
                    ReferenceEquals(capturedResource?.inventory, capturedInventory) &&
                    ReferenceEquals(capturedResource?.secondary_inventory,
                        capturedSecondary) &&
                    !drop.is_collected;
                string itemJson = SerializeItem(
                    capturedResource, ItemOwnershipContext.CampaignWorldState,
                    IsCapturedDropCurrent);
                if (!IsCapturedDropCurrent())
                    throw new InvalidOperationException("Captured snapshot scope changed during drop Item serialization.");
                string netId = captureProof != null
                    ? combat.GetSnapshotDropNetId(
                        drop, captureProof.LocalSteamId, IsCapturedDropCurrent)
                    : combat.GetSnapshotDropNetId(drop);
                if (!IsCapturedDropCurrent())
                    throw new InvalidOperationException("Captured drop changed during native net-ID lookup.");
                if (!IsValidSnapshotDropNetId(netId))
                    throw new InvalidOperationException("Drop snapshot identity could not be resolved to a bounded network ID.");
                if (pin != null)
                {
                    pin.NetId = netId;
                    pin.NetIdCaptured = true;
                }
                if (!IsCapturedDropCurrent())
                    throw new InvalidOperationException("Captured drop mapping changed after native net-ID lookup.");
                var entry = new InventoryDropEntry
                {
                    NetId = netId,
                    ItemJson = itemJson,
                    Position = ToWireVector3(
                        pin != null ? pin.Position : drop.transform.position),
                    ZoneId = drop.zone_id ?? string.Empty
                };
                entry.Fingerprint = BuildDropFingerprint(entry);
                result.Add(entry);
            }

            if (!IsCurrentOrUnscoped(isCurrent) ||
                (captureProof != null &&
                 !IsSnapshotCaptureProofPassiveCurrent(captureProof)))
                throw new InvalidOperationException("Captured snapshot scope changed after drop capture.");
            result.Sort((a, b) => string.CompareOrdinal(a.Fingerprint, b.Fingerprint));
            return result;
        }

        private static readonly HashSet<string> WithheldNestedSecondaryLogged =
            new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Names a withheld container or drop once (per key and process), with the
        /// reason. The bounded set keeps a world with many such items from
        /// filling the log: past 64 keys the set restarts.
        /// </summary>
        private static void NoteWithheldNestedSecondary(string key, string what)
        {
            if (WithheldNestedSecondaryLogged.Count >= 64)
                WithheldNestedSecondaryLogged.Clear();
            if (!WithheldNestedSecondaryLogged.Add(key ?? string.Empty))
                return;
            CoopMod.Logger.LogWarning(
                "[InventorySync] " + what + " (" + key + ") is withheld from inventory " +
                "synchronization: an item in it holds a secondary_inventory list that " +
                "the native item JSON cannot carry. Everything else is still synchronized; " +
                "its items stay where they are.");
        }

        private static void IndexItemOwner(Item item, WorldGameObject owner, int depth)
        {
            if (item == null || owner == null || depth > 4) return;
            ItemOwnerCache[item] = owner;
            IndexItemOwners(item.inventory, owner, depth + 1);
            IndexItemOwners(item.secondary_inventory, owner, depth + 1);
        }

        private static void IndexItemOwners(List<Item> items, WorldGameObject owner, int depth)
        {
            if (items == null) return;
            for (int i = 0; i < items.Count; i++) IndexItemOwner(items[i], owner, depth);
        }

    }
}
