using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Preparation-time craft target identity proof. Resolution reads only the
    /// frozen registry, never native first-match world lookups or lazy components.
    /// It does not certify a complete craft baseline or perpetual world identity.
    /// </summary>
    internal sealed class CraftSnapshotTargets
    {
        internal const int MaxSourceObjects = 131072;
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo ComponentsInited = typeof(WorldGameObject).GetField("_components_inited", PrivateInstance);
        private static readonly FieldInfo ComponentsManagerField = typeof(WorldGameObject).GetField("_components_manager", PrivateInstance);
        private static readonly FieldInfo ComponentsMap = typeof(ComponentsManager).GetField("_components", PrivateInstance);
        private static readonly FieldInfo WgoData = typeof(WorldGameObject).GetField("_data", PrivateInstance);
        private static readonly FieldInfo ItemParameters = typeof(Item).GetField("_params", PrivateInstance);
        private static readonly FieldInfo GameResTypes = typeof(GameRes).GetField("_res_type", PrivateInstance);
        private static readonly FieldInfo GameResValues = typeof(GameRes).GetField("_res_v", PrivateInstance);
        private static readonly FieldInfo GameResProgress = typeof(GameRes).GetField("_progress", PrivateInstance);

        private readonly MainGame game;
        private readonly GameSave save;
        private readonly WGORegistry registry;
        private readonly List<WorldGameObject> source;
        private readonly NativeWorldObjectIdentityIndex completeWorld;
        private readonly bool isCompleteWorld;
        private readonly WorldGameObject[] slots;
        private readonly Dictionary<WorldGameObject, Row> rows = new Dictionary<WorldGameObject, Row>(ReferenceComparer.Instance);
        private readonly Dictionary<long, Row> byId = new Dictionary<long, Row>();
        private bool invalid;

        private CraftSnapshotTargets(bool cachedOnly) : this(cachedOnly, false) { }

        private CraftSnapshotTargets(bool cachedOnly, bool fullWorld)
        {
            if (ComponentsInited == null || ComponentsManagerField == null || ComponentsMap == null)
                throw new InvalidOperationException("Native craft component identity fields are unavailable.");
            game = MainGame.me;
            save = game?.save;
            registry = WGORegistry.Instance;
            if (!Alive(game) || save == null || !Alive(registry))
                throw new InvalidOperationException("The craft world registry is not ready.");
            isCompleteWorld = fullWorld;
            if (fullWorld)
            {
                if (!NativeWorldObjectIdentityIndex.TryCapture(game, save, game.world,
                        game.world_root, registry, out var capturedCompleteWorld))
                    throw new InvalidOperationException("The native complete world identity could not be captured.");
                completeWorld = capturedCompleteWorld;
                source = completeWorld.WorldObjects;
            }
            else if (cachedOnly)
            {
                if (!registry.TryGetCurrentSnapshot(out var cached))
                    throw new InvalidOperationException("The craft world registry requires an explicit refresh.");
                source = cached;
            }
            else source = registry.SnapshotAll();
            if (source == null || source.Count > MaxSourceObjects)
                throw new InvalidOperationException("The craft world registry exceeds its complete bound.");
            slots = source.ToArray();
            for (int i = 0; i < slots.Length; i++)
            {
                WorldGameObject wgo = slots[i];
                // Preserve source slots, but do not mistake repeated references
                // from native registration for multiple distinct target objects.
                if (ReferenceEquals(wgo, null) || rows.ContainsKey(wgo)) continue;
                var row = new Row(wgo, i);
                rows.Add(wgo, row);
                if (!row.AliveAtCapture) continue;
                if (row.UniqueId > 0) AddIdentity(byId, row.UniqueId, row);
            }
        }

        public static bool TryCapture(out CraftSnapshotTargets targets) => TryCapture(false, out targets);

        /// <summary>One inactive-inclusive scene capture for a complete baseline only.</summary>
        public static bool TryCaptureComplete(out CraftSnapshotTargets targets) =>
            TryCapture(false, true, out targets);

        /// <summary>No registry rebuild, scene scan or native component initialization.</summary>
        public static bool TryCaptureCached(out CraftSnapshotTargets targets) => TryCapture(true, out targets);

        private static bool TryCapture(bool cachedOnly, out CraftSnapshotTargets targets) =>
            TryCapture(cachedOnly, false, out targets);

        private static bool TryCapture(bool cachedOnly, bool fullWorld,
            out CraftSnapshotTargets targets)
        {
            targets = null;
            if (!MainGame.game_started) return false;
            try
            {
                var candidate = new CraftSnapshotTargets(cachedOnly, fullWorld);
                if (!candidate.IsCurrent() || (fullWorld && !candidate.IsCompleteWorldCurrent())) return false;
                targets = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Detached unique references in their original source order. Includes
        /// uninitialized objects so capture can prove why they were excluded.
        /// Callers separately validate current identity and selection facts.
        /// </summary>
        public List<WorldGameObject> CopyCandidates()
        {
            var copy = new List<WorldGameObject>(rows.Count);
            for (int i = 0; i < slots.Length; i++)
            {
                var wgo = slots[i];
                if (!ReferenceEquals(wgo, null) && rows.TryGetValue(wgo, out var row) &&
                    row.Slot == i && row.AliveAtCapture) copy.Add(wgo);
            }
            return copy;
        }

        /// <summary>
        /// Frozen initialized craft identity only, without target suitability or
        /// invalidation side effects for unrelated uninitialized candidates.
        /// </summary>
        internal CraftComponent GetCapturedCraft(WorldGameObject candidate) =>
            !ReferenceEquals(candidate, null) && rows.TryGetValue(candidate, out var row) && row.HasCapturedCraft
                ? row.Craft : null;

        internal bool IsCompleteWorldCurrent() => isCompleteWorld && completeWorld != null &&
            IsCurrent() && completeWorld.IsCompleteWorldCurrent();

        /// <summary>
        /// Cheap passive lifetime proof used around per-entry callbacks. It
        /// pins world/session/index containers; candidate facts are proved by
        /// their own row methods, while the full census is checked at publish
        /// and admission boundaries.
        /// </summary>
        internal bool IsBaselineLifetimeCurrent() => !invalid && isCompleteWorld && completeWorld != null &&
            IsSourceCurrent() && completeWorld.IsCurrent();

        internal bool TryGetBaselineIdentity(WorldGameObject target,
            Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence, out WorldObjectAssetIdentity identity,
            out NativeWorldObjectOrigin origin)
        {
            identity = default(WorldObjectAssetIdentity);
            origin = default(NativeWorldObjectOrigin);
            return isCompleteWorld && completeWorld != null && IsTargetCurrent(target) &&
                completeWorld.TryGetIdentity(target, readIncarnationEvidence, out identity, out origin);
        }

        internal bool IsBaselineIdentityCurrent(WorldGameObject target,
            WorldObjectAssetIdentity identity, NativeWorldObjectOrigin origin,
            Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence) => isCompleteWorld && completeWorld != null &&
                IsTargetCurrent(target) && completeWorld.IsIdentityCurrent(
                    target, identity, origin, readIncarnationEvidence);

        internal bool TryResolveBaseline(CraftSync.CraftStateEntry entry,
            Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence, out WorldGameObject target)
        {
            target = null;
            if (!isCompleteWorld || completeWorld == null || entry == null ||
                !WorldObjectAssetIdentity.TryCreate(entry.ObjId, entry.CustomTag,
                    new Vector3(entry.PosX, entry.PosY, entry.PosZ), out var identity)) return false;
            return completeWorld.TryResolveExact(entry.UniqueId, entry.SpawnIncarnation, identity,
                readIncarnationEvidence, out target) && IsTargetCurrent(target);
        }

        internal bool TryCaptureAcceptedStationTargets(
            Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence,
            out CraftAcceptedStationTargets accepted)
        {
            accepted = null;
            if (!isCompleteWorld || completeWorld == null || !IsCompleteWorldCurrent()) return false;
            var captured = new CraftAcceptedStationTargets();
            try
            {
                List<WorldGameObject> candidates = CopyCandidates();
                for (int i = 0; i < candidates.Count; i++)
                {
                    WorldGameObject target = candidates[i];
                    if (target == null || target.unique_id <= 0) continue;
                    var evidence = readIncarnationEvidence == null
                        ? default(NativeWgoIncarnationEvidence)
                        : readIncarnationEvidence(target.unique_id);
                    captured.AddBaseline(target, evidence);
                }
                if (!IsCompleteWorldCurrent()) return false;
                accepted = captured;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal bool TryGetBaselineFacts(WorldGameObject candidate, out bool hasCraft,
            out bool removing, out bool hasRemovalIdentity, out bool removed, out bool dynamic,
            out bool initialized, out bool isPlayer, out CraftComponent craft)
        {
            hasCraft = removing = hasRemovalIdentity = removed = dynamic = initialized = isPlayer = false;
            craft = null;
            if (invalid || ReferenceEquals(candidate, null) || !rows.TryGetValue(candidate, out var row) ||
                !row.AliveAtCapture || !row.IsCurrent()) return false;
            hasCraft = row.HasCraft;
            removing = row.Removing;
            hasRemovalIdentity = row.HasRemovalIdentity;
            removed = row.Removed;
            dynamic = row.Dynamic;
            initialized = row.Initialized;
            isPlayer = row.Player;
            craft = row.HasCapturedCraft ? row.Craft : null;
            return true;
        }

        /// <summary>
        /// Terminal baseline proof over captured references and direct native
        /// fields only. It does not call WorldGameObject eligibility properties,
        /// initialize components, or consult definitions again.
        /// </summary>
        internal bool TryGetBaselineFactsPassively(WorldGameObject candidate, out bool hasCraft,
            out bool removing, out bool hasRemovalIdentity, out bool removed, out bool dynamic,
            out bool initialized, out bool isPlayer, out CraftComponent craft)
        {
            hasCraft = removing = hasRemovalIdentity = removed = dynamic = initialized = isPlayer = false;
            craft = null;
            if (invalid || ReferenceEquals(candidate, null) || !rows.TryGetValue(candidate, out var row) ||
                !row.AliveAtCapture || !row.IsBaselineCurrentPassively()) return false;
            hasCraft = row.HasCraft;
            removing = row.Removing;
            hasRemovalIdentity = row.HasRemovalIdentity;
            removed = row.Removed;
            dynamic = row.Dynamic;
            initialized = row.Initialized;
            isPlayer = row.Player;
            craft = row.HasCapturedCraft ? row.Craft : null;
            return true;
        }

        internal static bool TryReadBaselineProgressPassively(WorldGameObject target, out float progress,
            out Item data, out GameRes parameters)
        {
            progress = 0f; data = null; parameters = null;
            try
            {
                if (target == null || WgoData == null || ItemParameters == null || GameResProgress == null) return false;
                data = WgoData.GetValue(target) as Item;
                parameters = data == null ? null : ItemParameters.GetValue(data) as GameRes;
                if (parameters == null) return false;
                progress = (float)GameResProgress.GetValue(parameters);
                return Finite(progress) && ReferenceEquals(WgoData.GetValue(target), data) &&
                    ReferenceEquals(ItemParameters.GetValue(data), parameters) &&
                    SameFloat((float)GameResProgress.GetValue(parameters), progress);
            }
            catch (Exception) { return false; }
        }

        public bool TryResolve(CraftSync.CraftStateEntry entry, out WorldGameObject target) =>
            TryResolve(entry, null, null, out target, false);

        internal bool TryResolve(CraftSync.CraftStateEntry entry,
            CraftAcceptedStationTargets accepted, Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence,
            out WorldGameObject target, bool requireExactTag = false, bool requireCraft = true)
        {
            target = null;
            // A creation generation is a full baseline row's fact, which TryResolveBaseline proves
            // against the receiver's own replica. No sparse row or event identity carries one, so
            // a row met here that names one is refused rather than applied unverified.
            if (invalid || entry == null || entry.SpawnIncarnation != 0U ||
                !Finite(entry.PosX) || !Finite(entry.PosY) || !Finite(entry.PosZ)) return false;
            try
            {
                // Current protocol peers share the positive native ID assigned
                // while the save is loaded. A missing ID is terminal: tag or
                // position must never redirect this row to a different station.
                if (entry.UniqueId <= 0 || !byId.TryGetValue(entry.UniqueId, out Row selected) ||
                    !Select(selected, entry.ObjId, entry.CustomTag,
                        requireExactTag, requireCraft, out target)) return false;
                if (accepted != null && readIncarnationEvidence == null)
                { target = null; return false; }
                if (readIncarnationEvidence != null)
                {
                    NativeWgoIncarnationEvidence incarnation = readIncarnationEvidence(entry.UniqueId);
                    if (!CraftAcceptedStationTargets.IsValid(incarnation) ||
                        (accepted != null && !accepted.IsOrAttestsCurrentTarget(entry.UniqueId, target, incarnation)))
                    { target = null; return false; }
                    selected.BindIdentityEvidence(accepted, readIncarnationEvidence, incarnation);
                    bool current = requireCraft ? IsTargetCurrent(target) : IsCandidateCurrent(target);
                    if (!current) { target = null; return false; }
                }
                return true;
            }
            catch (Exception) { target = null; return false; }
        }

        /// <summary>
        /// Diagnostics only: which check refused <paramref name="entry"/> in TryResolve. It reads the
        /// captured rows and the identity evidence again and changes nothing.
        /// </summary>
        internal string DescribeResolveRefusal(CraftSync.CraftStateEntry entry,
            CraftAcceptedStationTargets accepted, Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence)
        {
            try
            {
                if (entry == null) return "no row";
                if (entry.SpawnIncarnation != 0U) return "the row names a creation generation";
                if (!Finite(entry.PosX) || !Finite(entry.PosY) || !Finite(entry.PosZ))
                    return "the row's position is not a number";
                if (entry.UniqueId <= 0) return "the row has no id";
                if (!IsSourceCurrent()) return "this game's object list changed while it was read";
                if (!byId.TryGetValue(entry.UniqueId, out Row row)) return "no object with this id is loaded here";
                if (row == null) return "two objects here share this id";
                if (!string.Equals(entry.ObjId, row.ObjectId, StringComparison.Ordinal))
                    return "the object with this id here is '" + row.ObjectId + "'";
                if (!row.AliveAtCapture) return "the object here was destroyed";
                if (!row.HasCapturedCraft)
                    return row.Initialized ? "the object here has no craft component" : "the object here was never woken";
                if (row.Removed) return "the object here is removed";
                if (!row.HasRemovalIdentity) return "the object here has no removal state";
                if (!row.CanResolve) return "the object here has no live transform";
                if (!ReferenceEquals(source[row.Slot], row.Target)) return "the object list slot changed";
                if (!row.IsCurrent()) return "the object here changed after it was read";
                if (readIncarnationEvidence == null)
                    return accepted != null ? "no identity reader" : "a later identity check failed";
                NativeWgoIncarnationEvidence incarnation = readIncarnationEvidence(entry.UniqueId);
                if (!CraftAcceptedStationTargets.IsValid(incarnation))
                    return "this game recorded the object as removed (" +
                        CraftAcceptedStationTargets.Describe(incarnation) + ")";
                string mismatch = accepted?.DescribeMismatch(entry.UniqueId, row.Target, incarnation);
                return mismatch ?? "a later identity check failed" + (invalid ? " (station list refused)" : string.Empty);
            }
            catch (Exception exception) { return "the check threw " + exception.GetType().Name; }
        }

        private bool Select(Row selected, string offeredObjectId, string offeredTag,
            bool requireExactTag, bool requireCraft, out WorldGameObject target)
        {
            target = null;
            // Null denotes a collision between distinct native objects. Exact
            // UID, object type, and tag together name the admitted station.
            if (selected == null || string.IsNullOrEmpty(offeredObjectId) ||
                !string.Equals(offeredObjectId, selected.ObjectId, StringComparison.Ordinal) ||
                (requireExactTag && !string.Equals(offeredTag ?? string.Empty,
                    selected.Tag ?? string.Empty, StringComparison.Ordinal)) ||
                !(requireCraft ? IsTargetCurrent(selected.Target) : IsCandidateCurrent(selected.Target))) return false;
            target = selected.Target;
            return true;
        }

        /// <summary>Full frozen candidate set proof before the first publication.</summary>
        public bool IsCurrent()
        {
            if (invalid) return false;
            try
            {
                if (!IsSourceCurrent()) return Reject();
                for (int i = 0; i < slots.Length; i++) if (!ReferenceEquals(source[i], slots[i])) return Reject();
                foreach (Row row in rows.Values) if (!row.IsCurrent()) return Reject();
                return true;
            }
            catch (Exception) { return Reject(); }
        }

        internal bool IsBaselineCurrentPassively()
        {
            if (invalid) return false;
            try
            {
                if (!IsSourceCurrent()) return false;
                for (int i = 0; i < slots.Length; i++)
                    if (!ReferenceEquals(source[i], slots[i])) return false;
                foreach (Row row in rows.Values) if (!row.IsBaselineCurrentPassively()) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Cheap selected-slot and native identity check around callbacks. Other
        /// same-count source slots are checked by IsCurrent before publication,
        /// not claimed to be locked across an entire callback-capable batch.
        /// </summary>
        public bool IsTargetCurrent(WorldGameObject target)
        {
            if (invalid) return false;
            try
            {
                return (!ReferenceEquals(target, null) && IsSourceCurrent() && rows.TryGetValue(target, out var row) &&
                    ReferenceEquals(source[row.Slot], target) && row.CanResolve && row.IsCurrent()) || Reject();
            }
            catch (Exception) { return Reject(); }
        }

        /// <summary>Candidate identity proof without requiring an initialized craft.</summary>
        public bool IsCandidateCurrent(WorldGameObject candidate)
        {
            if (invalid) return false;
            try
            {
                return (!ReferenceEquals(candidate, null) && IsSourceCurrent() && rows.TryGetValue(candidate, out var row) &&
                    row.AliveAtCapture && ReferenceEquals(source[row.Slot], candidate) && row.IsCurrent()) || Reject();
            }
            catch (Exception) { return Reject(); }
        }

        /// <summary>
        /// Passive: whether this game holds no usable station for the exact id. Not loaded (outside the chunks this
        /// game switched on) or loaded with its craft component not set up yet (an object this game never woke).
        /// A collision between two objects with one id, or a loaded station whose captured craft is in place, is
        /// not "absent": those still resolve or refuse by the strict rules. Never invalidates this capture.
        /// </summary>
        internal bool IsStationAbsentHere(long uniqueId, out bool loaded)
        {
            loaded = false;
            if (invalid || uniqueId <= 0) return false;
            if (!byId.TryGetValue(uniqueId, out Row row)) return true;
            if (row == null || !row.AliveAtCapture) return false;
            loaded = true;
            return !row.HasCapturedCraft && !row.Removed;
        }

        internal CraftComponent GetCraft(WorldGameObject target) =>
            IsTargetCurrent(target) ? rows[target].Craft : null;

        private bool Reject() { invalid = true; return false; }

        private bool IsSourceCurrent() => MainGame.game_started && Alive(game) && Alive(registry) &&
            ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
            ReferenceEquals(WGORegistry.Instance, registry) && source.Count == slots.Length &&
            (isCompleteWorld
                ? completeWorld != null && ReferenceEquals(source, completeWorld.WorldObjects) &&
                    completeWorld.IsCurrent()
                : registry.IsCurrentSnapshot(source));

        private static void AddIdentity<TKey>(Dictionary<TKey, Row> index, TKey key, Row row)
        {
            if (index.ContainsKey(key)) index[key] = null;
            else index.Add(key, row);
        }

        private sealed class Row
        {
            internal readonly WorldGameObject Target;
            internal readonly int Slot;
            internal readonly bool AliveAtCapture;
            internal readonly long UniqueId;
            internal readonly string ObjectId, Tag;
            internal readonly Vector3 Position;
            internal readonly CraftComponent Craft;
            private readonly ComponentsManager components;
            private readonly IDictionary componentMap;
            private readonly WorldGameObject componentsOwner, craftOwner;
            internal readonly bool Initialized, Removed, Removing, HasRemovalIdentity, Dynamic, HasCraft;
            internal readonly bool Player;
            private readonly Item data;
            private readonly Transform transform;
            private readonly GameObject gameObject;
            private readonly ObjectDefinition definition;
            private Func<bool> identityEvidenceCurrent;

            internal Row(WorldGameObject target, int slot)
            {
                Target = target; Slot = slot; AliveAtCapture = Alive(target);
                if (!AliveAtCapture) return;
                UniqueId = target.unique_id; ObjectId = target.obj_id; Tag = target.custom_tag;
                transform = target.transform; gameObject = target.gameObject;
                if (Alive(transform)) Position = transform.position;
                definition = target.obj_def;
                Removed = target.is_removed; Dynamic = definition?.dynamic_mob == true;
                HasCraft = definition != null && definition.has_craft;
                Player = target.is_player || string.Equals(target.obj_id, "0", StringComparison.Ordinal);
                data = target.data;
                // Read the native eligibility bit without initializing a
                // component. Missing removal state remains an uncertainty for
                // baseline census callers; sparse resolution keeps its legacy
                // behavior for unrelated incomplete objects.
                try { Removing = target.is_removing; HasRemovalIdentity = true; }
                catch (Exception) { }
                Initialized = (bool)ComponentsInited.GetValue(target);
                components = ComponentsManagerField.GetValue(target) as ComponentsManager;
                if (components != null)
                {
                    componentsOwner = components.wgo;
                    componentMap = ComponentsMap.GetValue(components) as IDictionary;
                    Craft = componentMap?[typeof(CraftComponent)] as CraftComponent;
                    craftOwner = Craft?.wgo;
                }
            }

            internal bool HasCapturedCraft => AliveAtCapture && Initialized && components != null && Craft != null &&
                ReferenceEquals(componentsOwner, Target) && ReferenceEquals(craftOwner, Target);

            internal bool CanResolve => HasCapturedCraft &&
                Alive(transform) && Alive(gameObject) && definition != null && !Removed && HasRemovalIdentity &&
                Finite(Position.x) && Finite(Position.y) && Finite(Position.z);

            internal bool IsCurrent()
            {
                if (Alive(Target) != AliveAtCapture) return false;
                if (!AliveAtCapture) return true;
                if (!ReferenceEquals(Target.transform, transform) || !ReferenceEquals(Target.gameObject, gameObject) ||
                    !ReferenceEquals(Target.obj_def, definition) || Target.unique_id != UniqueId ||
                    !string.Equals(Target.obj_id, ObjectId, StringComparison.Ordinal) ||
                    !string.Equals(Target.custom_tag, Tag, StringComparison.Ordinal) ||
                    Target.is_removed != Removed || (definition?.dynamic_mob == true) != Dynamic ||
                    (definition != null && definition.has_craft) != HasCraft ||
                    (Target.is_player || string.Equals(Target.obj_id, "0", StringComparison.Ordinal)) != Player ||
                    !ReferenceEquals(Target.data, data) ||
                    (TryReadRemoving(Target, out bool removingNow) != HasRemovalIdentity) ||
                    (HasRemovalIdentity && removingNow != Removing) ||
                    (bool)ComponentsInited.GetValue(Target) != Initialized ||
                    !ReferenceEquals(ComponentsManagerField.GetValue(Target), components)) return false;
                if (Alive(transform))
                {
                    Vector3 now = transform.position;
                    if (!now.x.Equals(Position.x) || !now.y.Equals(Position.y) || !now.z.Equals(Position.z)) return false;
                }
                else if (!ReferenceEquals(transform, null)) return false;
                if (!Alive(gameObject) && !ReferenceEquals(gameObject, null)) return false;
                return (components == null || (ReferenceEquals(components.wgo, componentsOwner) &&
                    ReferenceEquals(ComponentsMap.GetValue(components), componentMap) &&
                    ReferenceEquals(componentMap?[typeof(CraftComponent)], Craft) && ReferenceEquals(Craft?.wgo, craftOwner))) &&
                    (identityEvidenceCurrent == null || identityEvidenceCurrent());
            }

            internal void BindIdentityEvidence(CraftAcceptedStationTargets accepted,
                Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence,
                NativeWgoIncarnationEvidence expectedIncarnation)
            {
                if (readIncarnationEvidence == null) return;
                long id = UniqueId;
                WorldGameObject target = Target;
                Func<bool> proof = () =>
                {
                    try
                    {
                        if (id <= 0 || target == null || target.unique_id != id) return false;
                        NativeWgoIncarnationEvidence current = readIncarnationEvidence(id);
                        return CraftAcceptedStationTargets.IsValid(current) &&
                            CraftAcceptedStationTargets.SameIncarnation(expectedIncarnation, current) &&
                            (accepted == null || accepted.IsOrAttestsCurrentTarget(id, target, current));
                    }
                    catch (Exception) { return false; }
                };
                Func<bool> previous = identityEvidenceCurrent;
                identityEvidenceCurrent = previous == null ? proof : (Func<bool>)(() => previous() && proof());
            }

            internal bool IsBaselineCurrentPassively()
            {
                if (Alive(Target) != AliveAtCapture) return false;
                if (!AliveAtCapture) return true;
                if (!ReferenceEquals(Target.transform, transform) || !ReferenceEquals(Target.gameObject, gameObject) ||
                    !ReferenceEquals(Target.obj_def, definition) || Target.unique_id != UniqueId ||
                    !string.Equals(Target.obj_id, ObjectId, StringComparison.Ordinal) ||
                    !string.Equals(Target.custom_tag, Tag, StringComparison.Ordinal) ||
                    Target.is_removed != Removed || (definition?.dynamic_mob == true) != Dynamic ||
                    (definition != null && definition.has_craft) != HasCraft ||
                    (Target.is_player || string.Equals(Target.obj_id, "0", StringComparison.Ordinal)) != Player ||
                    WgoData == null || !ReferenceEquals(WgoData.GetValue(Target), data) ||
                    (bool)ComponentsInited.GetValue(Target) != Initialized ||
                    !ReferenceEquals(ComponentsManagerField.GetValue(Target), components)) return false;
                if (HasRemovalIdentity && (!TryReadRemovingPassively(data, out bool removingNow) || removingNow != Removing))
                    return false;
                if (Alive(transform))
                {
                    Vector3 now = transform.position;
                    if (!now.x.Equals(Position.x) || !now.y.Equals(Position.y) || !now.z.Equals(Position.z)) return false;
                }
                else if (!ReferenceEquals(transform, null)) return false;
                if (!Alive(gameObject) && !ReferenceEquals(gameObject, null)) return false;
                return components == null || (ReferenceEquals(components.wgo, componentsOwner) &&
                    ReferenceEquals(ComponentsMap.GetValue(components), componentMap) &&
                    ReferenceEquals(componentMap?[typeof(CraftComponent)], Craft) &&
                    ReferenceEquals(Craft?.wgo, craftOwner));
            }

            private static bool TryReadRemovingPassively(Item data, out bool removing)
            {
                removing = false;
                if (data == null || ItemParameters == null || GameResTypes == null || GameResValues == null) return false;
                GameRes parameters = ItemParameters.GetValue(data) as GameRes;
                var types = parameters == null ? null : GameResTypes.GetValue(parameters) as List<string>;
                var values = parameters == null ? null : GameResValues.GetValue(parameters) as List<float>;
                if (types == null || values == null || types.Count != values.Count) return false;
                float value = 0f;
                for (int i = 0; i < types.Count; i++)
                    if (string.Equals(types[i], "_removing", StringComparison.Ordinal)) { value = values[i]; break; }
                if (!Finite(value) || !ReferenceEquals(ItemParameters.GetValue(data), parameters) ||
                    !ReferenceEquals(GameResTypes.GetValue(parameters), types) ||
                    !ReferenceEquals(GameResValues.GetValue(parameters), values)) return false;
                removing = value > 0.1f;
                return true;
            }

            private static bool TryReadRemoving(WorldGameObject target, out bool value)
            {
                value = false;
                try { value = target.is_removing; return true; }
                catch (Exception) { return false; }
            }
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool SameFloat(float left, float right) =>
            BitConverter.ToInt32(BitConverter.GetBytes(left), 0) == BitConverter.ToInt32(BitConverter.GetBytes(right), 0);
        private static bool Alive(object value) => !ReferenceEquals(value, null) &&
            (!(value is UnityEngine.Object native) || native != null);

        private sealed class ReferenceComparer : IEqualityComparer<WorldGameObject>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();
            public bool Equals(WorldGameObject a, WorldGameObject b) => ReferenceEquals(a, b);
            public int GetHashCode(WorldGameObject value) => RuntimeHelpers.GetHashCode(value);
        }
    }

    /// <summary>
    /// Positive station IDs admitted by the last full baseline, bound to the
    /// exact native object lifetime and WGO incarnation. A new ID enters when
    /// WGOStateSync supplies a current non-base incarnation, or when its object
    /// is still the save-loaded original (base generation, never removed).
    /// </summary>
    internal sealed class CraftAcceptedStationTargets
    {
        private sealed class Binding
        {
            internal readonly WorldGameObject Target;
            internal readonly NativeWgoIncarnationEvidence Incarnation;
            internal Binding(WorldGameObject target, NativeWgoIncarnationEvidence incarnation)
            {
                Target = target; Incarnation = incarnation;
            }
        }

        private readonly Dictionary<long, Binding> byId = new Dictionary<long, Binding>();
        private readonly HashSet<long> ambiguousIds = new HashSet<long>();

        internal void AddBaseline(WorldGameObject target, NativeWgoIncarnationEvidence incarnation)
        {
            long id = target.unique_id;
            if (id <= 0) return;
            if (ambiguousIds.Contains(id)) return;
            if (byId.ContainsKey(id))
            {
                byId.Remove(id);
                ambiguousIds.Add(id);
                return;
            }
            byId.Add(id, new Binding(target, incarnation));
        }

        internal bool IsOrAttestsCurrentTarget(long id, WorldGameObject target,
            Func<long, NativeWgoIncarnationEvidence> readIncarnationEvidence)
        {
            if (id <= 0 || target == null || target.unique_id != id || ambiguousIds.Contains(id) ||
                readIncarnationEvidence == null) return false;
            NativeWgoIncarnationEvidence current;
            try { current = readIncarnationEvidence(id); }
            catch (Exception) { return false; }
            return IsOrAttestsCurrentTarget(id, target, current);
        }

        internal bool IsOrAttestsCurrentTarget(long id, WorldGameObject target,
            NativeWgoIncarnationEvidence current)
        {
            if (id <= 0 || target == null || target.unique_id != id || ambiguousIds.Contains(id) || !IsValid(current)) return false;
            if (byId.TryGetValue(id, out Binding accepted))
                return ReferenceEquals(accepted.Target, target) &&
                    SameIncarnation(accepted.Incarnation, current);

            // A post-baseline target needs its own incarnation proof. Bind the first exact candidate so a
            // later same-ID replacement cannot inherit that proof from the previous object. A host-created
            // station proves a live generation above the base. A save-loaded station proves the base
            // generation: no removal was ever recorded for it and no newer generation replaced it, so it is
            // the object both games loaded from the save. A joiner's baseline names only stations in the
            // host's active chunks at join time (the morgue table during an autopsy was not), so a save-loaded
            // station first met here is admitted and bound exactly as a baseline row is.
            bool saveLoadedOriginal = !current.HasRemovedIncarnation &&
                (!current.HasLiveIncarnation || current.LiveIncarnation == 1U); // 1 = WGOStateSync.BaseIncarnation
            if (!saveLoadedOriginal && (!current.HasLiveIncarnation || current.LiveIncarnation <= 1U)) return false;
            byId.Add(id, new Binding(target, current));
            return true;
        }

        /// <summary>Diagnostics only: why IsOrAttestsCurrentTarget would refuse; null when it would not.</summary>
        internal string DescribeMismatch(long id, WorldGameObject target, NativeWgoIncarnationEvidence current)
        {
            if (ambiguousIds.Contains(id)) return "two objects with this id were met here before";
            if (byId.TryGetValue(id, out Binding accepted))
            {
                if (!ReferenceEquals(accepted.Target, target))
                    return "a different object with this id was accepted earlier";
                if (!SameIncarnation(accepted.Incarnation, current))
                    return "accepted at " + Describe(accepted.Incarnation) + ", now " + Describe(current);
                return null;
            }
            bool saveLoadedOriginal = !current.HasRemovedIncarnation &&
                (!current.HasLiveIncarnation || current.LiveIncarnation == 1U);
            if (!saveLoadedOriginal && (!current.HasLiveIncarnation || current.LiveIncarnation <= 1U))
                return "first met here without a live generation (" + Describe(current) + ")";
            return null;
        }

        internal static string Describe(NativeWgoIncarnationEvidence value) =>
            "live " + (value.HasLiveIncarnation ? value.LiveIncarnation.ToString() : "-") +
            ", removed " + (value.HasRemovedIncarnation ? value.RemovedIncarnation.ToString() : "-");

        internal static bool IsValid(NativeWgoIncarnationEvidence value) =>
            !value.HasRemovedIncarnation ||
            (value.HasLiveIncarnation && value.LiveIncarnation > value.RemovedIncarnation);

        // No live generation recorded and the base generation (1, WGOStateSync.BaseIncarnation) are the same
        // object: the one both games loaded from the save (WGOStateSync.IncarnationFor reads "none held" as the
        // base). A receiver records the base only when a host frame for the object arrives, so a station bound
        // before that frame stays bound after it (live 12-04: the autopsy table refused every craft state once
        // a body was put on it). A replacement always carries a generation above the base, and the bound
        // object itself is compared separately.
        internal static uint EffectiveLiveIncarnation(NativeWgoIncarnationEvidence value) =>
            value.HasLiveIncarnation ? value.LiveIncarnation : 1U;

        internal static bool SameIncarnation(NativeWgoIncarnationEvidence left,
            NativeWgoIncarnationEvidence right) =>
            EffectiveLiveIncarnation(left) == EffectiveLiveIncarnation(right) &&
            left.HasRemovedIncarnation == right.HasRemovedIncarnation &&
            left.RemovedIncarnation == right.RemovedIncarnation;
    }
}
