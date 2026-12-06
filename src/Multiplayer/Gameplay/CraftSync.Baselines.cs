using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum CraftBaselineApplyOutcome
    {
        Deferred,
        Partial,
        Applied,
        Stale
    }

    public partial class CraftSync
    {
        private bool capturingCraftBaseline, applyingCraftBaseline;
        private CraftReceiverBaselineLifetime receiverCraftBaselineLifetime;

        private sealed class CraftBaselineSelectionFact
        {
            private readonly WorldGameObject target;
            private readonly CraftSnapshotTargets targets;
            private readonly bool hasCraft, removing, hasRemovalIdentity, removed, dynamic, initialized, isPlayer;
            private readonly CraftComponent craft;
            private readonly bool hasProgress;
            private readonly Item progressData;
            private readonly GameRes progressParameters;
            private readonly float progress;
            private readonly bool meaningful;
            private readonly bool hasIdentity;
            private readonly WorldObjectAssetIdentity identity;
            private readonly NativeWorldObjectOrigin origin;
            internal readonly bool Eligible;

            private CraftBaselineSelectionFact(WorldGameObject target, CraftSnapshotTargets targets,
                bool hasCraft, bool removing, bool hasRemovalIdentity, bool removed, bool dynamic,
                bool initialized, bool isPlayer, CraftComponent craft, bool hasProgress, Item progressData,
                GameRes progressParameters, float progress, bool meaningful, bool hasIdentity,
                WorldObjectAssetIdentity identity, NativeWorldObjectOrigin origin, bool eligible)
            {
                this.target = target; this.targets = targets; this.hasCraft = hasCraft;
                this.removing = removing; this.hasRemovalIdentity = hasRemovalIdentity;
                this.removed = removed; this.dynamic = dynamic; this.initialized = initialized;
                this.isPlayer = isPlayer; this.craft = craft; this.hasProgress = hasProgress; this.progressData = progressData;
                this.progressParameters = progressParameters; this.progress = progress;
                this.meaningful = meaningful; this.hasIdentity = hasIdentity; this.identity = identity;
                this.origin = origin; Eligible = eligible;
            }

            /// <summary>The refusal for a craft station whose world identity cannot be proven.</summary>
            internal const string UnprovableIdentityRefusal = "craft station has no provable world identity";

            internal static bool TryCapture(WorldGameObject target, CraftSnapshotTargets targets,
                WorldGameObject player, out CraftBaselineSelectionFact fact) =>
                TryCapture(target, targets, player, out fact, out _);

            internal static bool TryCapture(WorldGameObject target, CraftSnapshotTargets targets,
                WorldGameObject player, out CraftBaselineSelectionFact fact, out string refusal)
            {
                fact = null;
                refusal = null;
                if (!targets.TryGetBaselineFacts(target, out bool hasCraft, out bool removing,
                        out bool hasRemovalIdentity, out bool removed, out bool dynamic,
                        out bool initialized, out bool isPlayer, out CraftComponent craft))
                {
                    refusal = "object facts changed or unavailable";
                    return false;
                }
                bool excluded = ReferenceEquals(target, player) || isPlayer || removed || dynamic;
                bool hasProgress = CraftNativeCapture.TryReadProgress(target, out float progress,
                    out Item progressData, out GameRes progressParameters);
                // An object with no craft definition, no craft component, no removal
                // mark and no started progress holds no craft state, so it cannot be a
                // baseline row. The game never gives a definition to a world object
                // with an empty id, and such an object refused the whole census before.
                // Its removal mark lives in its data, so no data means no mark.
                bool holdsNoCraftState = craft == null && !hasCraft &&
                    (hasRemovalIdentity ? !removing : ReferenceEquals(target.data, null)) &&
                    !(hasProgress && progress > 0f);
                if (!excluded && !holdsNoCraftState && (!hasRemovalIdentity || target.obj_def == null))
                {
                    refusal = hasRemovalIdentity ? "no object definition" : "removal state unreadable";
                    return false;
                }
                if (!excluded && !holdsNoCraftState && !hasProgress && !hasCraft && !removing)
                {
                    refusal = "progress unreadable";
                    return false;
                }
                bool meaningful = !excluded && craft != null &&
                    CraftNativeCapture.HasMeaningfulRetainedState(target, craft);
                bool eligible = !excluded && (hasCraft || removing || (hasProgress && progress > 0f) || meaningful);
                if (eligible && (!initialized || craft == null))
                {
                    refusal = initialized ? "craft station without a craft component" : "craft station not initialized";
                    return false;
                }
                bool hasIdentity = false;
                WorldObjectAssetIdentity identity = default(WorldObjectAssetIdentity);
                NativeWorldObjectOrigin origin = default(NativeWorldObjectOrigin);
                if (eligible)
                {
                    // A station this peer received as a host creation of this session is named by
                    // its live generation, an identity both peers hold: the row carries it
                    // (CreationGeneration) and a receiver proves it against its own replica
                    // before any install. It usually has no saved row. Once the host has saved,
                    // it has one, and the live generation still outranks it, so the row keeps
                    // naming that generation.
                    if (!targets.TryGetBaselineIdentity(target, ReadBaselineIncarnationEvidence,
                            out identity, out origin) ||
                        origin.Kind == NativeWorldObjectOriginKind.Unknown)
                    {
                        refusal = UnprovableIdentityRefusal;
                        return false;
                    }
                    hasIdentity = true;
                }
                fact = new CraftBaselineSelectionFact(target, targets, hasCraft, removing,
                    hasRemovalIdentity, removed, dynamic, initialized, isPlayer, craft, hasProgress,
                    progressData, progressParameters, progress, meaningful, hasIdentity, identity,
                    origin, eligible);
                if (fact.IsCurrent()) return true;
                refusal = "selection changed during capture";
                return false;
            }

            internal bool IsCurrent()
            {
                if (!targets.IsCandidateCurrent(target) ||
                    !targets.TryGetBaselineFacts(target, out bool currentHasCraft, out bool currentRemoving,
                        out bool currentHasRemovalIdentity, out bool currentRemoved, out bool currentDynamic,
                        out bool currentInitialized, out bool currentIsPlayer, out CraftComponent currentCraft) ||
                    currentHasCraft != hasCraft || currentRemoving != removing ||
                    currentHasRemovalIdentity != hasRemovalIdentity || currentRemoved != removed ||
                    currentDynamic != dynamic || currentInitialized != initialized || currentIsPlayer != isPlayer ||
                    !ReferenceEquals(currentCraft, craft)) return false;
                bool currentHasProgress = CraftNativeCapture.TryReadProgress(target, out float currentProgress,
                    out Item currentData, out GameRes currentParameters);
                if (currentHasProgress != hasProgress || !ReferenceEquals(currentData, progressData) ||
                    !ReferenceEquals(currentParameters, progressParameters) ||
                    (currentHasProgress && !SameCraftFloat(currentProgress, progress))) return false;
                bool currentMeaningful = !ReferenceEquals(target, MainGame.me?.player) &&
                    !currentIsPlayer && !currentRemoved && !currentDynamic && currentCraft != null &&
                    CraftNativeCapture.HasMeaningfulRetainedState(target, currentCraft);
                bool currentEligible = !ReferenceEquals(target, MainGame.me?.player) &&
                    !currentIsPlayer && !currentRemoved && !currentDynamic &&
                    (currentHasCraft || currentRemoving || (currentHasProgress && currentProgress > 0f) || currentMeaningful);
                return currentMeaningful == meaningful && currentEligible == Eligible &&
                    currentEligible == hasIdentity && (!hasIdentity || targets.IsBaselineIdentityCurrent(
                        target, identity, origin, ReadBaselineIncarnationEvidence));
            }

            internal bool IsPassivelyCurrent(WorldGameObject player)
            {
                if (!targets.TryGetBaselineFactsPassively(target, out bool currentHasCraft,
                        out bool currentRemoving, out bool currentHasRemovalIdentity, out bool currentRemoved,
                        out bool currentDynamic, out bool currentInitialized, out bool currentIsPlayer,
                        out CraftComponent currentCraft) ||
                    currentHasCraft != hasCraft || currentRemoving != removing ||
                    currentHasRemovalIdentity != hasRemovalIdentity || currentRemoved != removed ||
                    currentDynamic != dynamic || currentInitialized != initialized || currentIsPlayer != isPlayer ||
                    !ReferenceEquals(currentCraft, craft)) return false;
                bool currentHasProgress = CraftSnapshotTargets.TryReadBaselineProgressPassively(
                    target, out float currentProgress, out Item currentData, out GameRes currentParameters);
                if (currentHasProgress != hasProgress || !ReferenceEquals(currentData, progressData) ||
                    !ReferenceEquals(currentParameters, progressParameters) ||
                    (currentHasProgress && !SameCraftFloat(currentProgress, progress))) return false;
                bool excluded = ReferenceEquals(target, player) || currentIsPlayer || currentRemoved || currentDynamic;
                bool currentMeaningful = !excluded && currentCraft != null &&
                    CraftNativeCapture.HasMeaningfulRetainedState(target, currentCraft);
                bool currentEligible = !excluded &&
                    (currentHasCraft || currentRemoving || (currentHasProgress && currentProgress > 0f) || currentMeaningful);
                return currentMeaningful == meaningful && currentEligible == Eligible &&
                    currentEligible == hasIdentity && (!hasIdentity || targets.IsBaselineIdentityCurrent(
                        target, identity, origin, ReadBaselineIncarnationEvidence));
            }

            internal WorldGameObject Target => target;

            // Which rule made this object a station, for the census tally line only.
            internal string EligibleReason => !Eligible ? null : hasCraft ? "has_craft" : removing ? "removing" :
                hasProgress && progress > 0f ? "progress" : RetainedStateReason;

            internal const string RetainedStateReason = "craft state";

            // The generation a baseline row of this station travels as: the one the host issued for a station it
            // created in this session, saved since or not. A station from an earlier session carries none, and the
            // peer that takes the row proves a carried generation against its own replica before any install.
            internal uint CreationGeneration => origin.Kind == NativeWorldObjectOriginKind.SharedSpawn
                ? origin.SpawnIncarnation : 0U;
        }

        private static NativeWgoIncarnationEvidence ReadBaselineIncarnationEvidence(long uniqueId)
        {
            WGOStateSync sync = WGOStateSync.Instance;
            return sync != null ? sync.ReadNativeIdentityIncarnationEvidence(uniqueId) : default;
        }

        private sealed class CraftBaselineRow
        {
            internal WorldGameObject Target;
            internal CraftComponent Craft;
            internal CraftNativeCapture Native;
            internal CraftNativePreservation Preservation;
            internal CraftPolicy Policy;
            internal CraftStateEntry Entry;
        }

        private sealed class CraftBaselineProof
        {
            internal CraftSnapshotContext Context;
            internal CraftSnapshotTargets Targets;
            internal Func<bool> Ready;
            internal CraftBaselineNativeContentPins Content;
            internal readonly List<CraftBaselineSelectionFact> Selection = new List<CraftBaselineSelectionFact>();
            internal readonly Dictionary<WorldGameObject, CraftBaselineSelectionFact> SelectionByTarget =
                new Dictionary<WorldGameObject, CraftBaselineSelectionFact>(CraftTargetReferenceComparer.Instance);
            internal readonly Dictionary<WorldGameObject, int> SelectionIndexByTarget =
                new Dictionary<WorldGameObject, int>(CraftTargetReferenceComparer.Instance);
            internal readonly List<CraftBaselineRow> Rows = new List<CraftBaselineRow>();
            internal readonly Dictionary<WorldGameObject, CraftBaselineRow> ByTarget =
                new Dictionary<WorldGameObject, CraftBaselineRow>(CraftTargetReferenceComparer.Instance);
            internal WorldGameObject ApplyingTarget;
            // Stations of this peer's census that the host did not offer. They
            // keep the state this peer received with the world.
            internal readonly HashSet<WorldGameObject> KeptAsReceived =
                new HashSet<WorldGameObject>(CraftTargetReferenceComparer.Instance);
            // Eligible stations of this peer whose craft state could not be read.
            // They are left out of the baseline and keep the state this peer has
            // (a joiner: the state it received with the world).
            internal readonly HashSet<WorldGameObject> LeftOut =
                new HashSet<WorldGameObject>(CraftTargetReferenceComparer.Instance);
            private bool invalid;

            /// <summary>
            /// Moves every census row the offer did not name out of the rows the
            /// baseline applies. Returns how many rows it moved.
            /// </summary>
            internal int KeepUnoffered(HashSet<WorldGameObject> offered)
            {
                int kept = 0;
                for (int i = Rows.Count - 1; i >= 0; i--)
                {
                    WorldGameObject target = Rows[i].Target;
                    if (offered.Contains(target)) continue;
                    Rows.RemoveAt(i);
                    ByTarget.Remove(target);
                    KeptAsReceived.Add(target);
                    kept++;
                }
                return kept;
            }

            internal bool IsCurrent()
            {
                if (invalid || Context == null || Targets == null ||
                    (Ready != null && !SafeReady())) return Reject();
                return IsPassivelyCurrent();
            }

            internal bool IsCompleteWorldCurrent()
            {
                if (!IsCurrent() || !Targets.IsCompleteWorldCurrent()) return false;
                for (int i = 0; i < Selection.Count; i++)
                {
                    var fact = Selection[i];
                    if (ReferenceEquals(fact.Target, ApplyingTarget)) continue;
                    if (!fact.IsPassivelyCurrent(Context.Player)) return Reject();
                }
                foreach (var pair in ByTarget)
                {
                    CraftBaselineRow row = pair.Value;
                    if (ReferenceEquals(row.Target, ApplyingTarget)) continue;
                    if (!row.Native.IsCurrent() || !row.Preservation.IsCurrent() ||
                        !row.Policy.EqualsPolicy(Context.Receiver.CaptureCraftPolicy(row.Target.unique_id)))
                        return Reject();
                }
                return Content == null || Content.IsCurrent();
            }

            internal bool IsPassivelyCurrent()
            {
                if (invalid || Context == null || Targets == null ||
                    !Context.IsBaselineContextPassivelyCurrent() || !Targets.IsBaselineLifetimeCurrent())
                    return Reject();
                return true;
            }

            internal bool IsTargetCurrent(WorldGameObject target)
            {
                bool applying = ReferenceEquals(target, ApplyingTarget);
                if (!IsCurrent() || target == null ||
                    !SelectionByTarget.TryGetValue(target, out var fact) ||
                    (!applying && !fact.IsPassivelyCurrent(Context.Player)) ||
                    (Content != null && !Content.IsTargetCurrent(target))) return Reject();
                if (!ByTarget.TryGetValue(target, out var row) || applying)
                    return true;
                if (!row.Native.IsCurrent() || !row.Preservation.IsCurrent() ||
                    !row.Policy.EqualsPolicy(Context.Receiver.CaptureCraftPolicy(target.unique_id))) return Reject();
                return true;
            }

            internal bool BeginApply(CraftBaselineRow row, PreparedCraftEntry prepared)
            {
                if (row == null || ApplyingTarget != null || !ByTarget.ContainsKey(row.Target) ||
                    !IsTargetCurrent(row.Target))
                    return false;
                if (prepared == null || Content == null ||
                    !Content.AllowPlannedWrites(row.Target, prepared.Entry, prepared.Preservation,
                        ExpectedAppliedProgress(row, prepared.Entry,
                            Context.Receiver.KeepsLargerProgress(row.Craft, row.Target.unique_id, row.Target)))) return Reject();
                ApplyingTarget = row.Target;
                return true;
            }

            internal bool EndApply(CraftBaselineRow row)
            {
                if (row == null || !ReferenceEquals(ApplyingTarget, row.Target) ||
                    Content == null || !Content.IsTargetCurrent(row.Target) ||
                    !CraftNativeCapture.TryCapture(row.Target, row.Craft, out var native) ||
                    !CraftNativePreservation.TryCapture(row.Target, row.Craft, out var preservation) ||
                    !ReplaceSelection(row.Target)) return Reject();
                row.Native = native;
                row.Preservation = preservation;
                row.Policy = Context.Receiver.CaptureCraftPolicy(row.Target.unique_id);
                ApplyingTarget = null;
                return IsCurrent();
            }

            // The progress ApplyEntry writes for this row: the offered value,
            // except at shared work and over a client's own work on the item
            // it went on with, where the larger value stays.
            private static float ExpectedAppliedProgress(CraftBaselineRow row, CraftStateEntry entry,
                bool keepsLargerProgress)
            {
                CraftStateEntry before = row.Native.CopyEntry();
                bool sameActiveOperation = row.Craft.is_crafting && entry.IsCrafting &&
                    row.Craft.current_craft != null &&
                    row.Craft.current_craft.id == entry.CurrentCraftId;
                float progress = sameActiveOperation && keepsLargerProgress
                    ? Mathf.Max(before.Progress, entry.Progress)
                    : entry.Progress;
                return Mathf.Clamp01(progress);
            }

            private bool ReplaceSelection(WorldGameObject target)
            {
                if (!SelectionIndexByTarget.TryGetValue(target, out int index) ||
                    !TryCaptureSelection(target, out var replacement) || !replacement.Eligible) return false;
                Selection[index] = replacement;
                SelectionByTarget[target] = replacement;
                return true;
            }

            private bool TryCaptureSelection(WorldGameObject target, out CraftBaselineSelectionFact fact) =>
                CraftBaselineSelectionFact.TryCapture(target, Targets, Context.Player, out fact);

            private bool SafeReady()
            {
                try { return Ready(); }
                catch (Exception) { return false; }
            }

            private bool Reject() { invalid = true; return false; }
        }

        private sealed class CraftBaselineNativeContentPins
        {
            // Local bounds only. They scale with CraftSnapshotCodec.MaxEntries (8x the
            // stations, 8x the objects and values the old 2,048-station bounds allowed).
            private const int MaxObjects = 262144, MaxDepth = 16, MaxValues = 524288, MaxListEntries = 8192;
            private static readonly BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            private static readonly FieldInfo WgoData = typeof(WorldGameObject).GetField("_data", InstanceFields);
            private static readonly FieldInfo ItemParameters = typeof(Item).GetField("_params", InstanceFields);
            private static readonly string[] ItemFields =
            {
                "chance_group", "common_chance", "drop_zone_id", "equipped_as", "id", "inventory",
                "is_unique", "linked_id", "max_value", "min_value", "multiquality_items",
                "secondary_inventory", "self_chance", "sub_name", "value", "_params", "worker_unique_id"
            };
            private static readonly string[] GameResFields = { "_res_type", "_res_v", "_hp", "_progress", "_money", "_durability" };
            private static readonly string[] ExpressionFields = { "_expression", "_simplified", "_simpified_float", "default_value" };
            private readonly Dictionary<WorldGameObject, List<ObjectPin>> scopes =
                new Dictionary<WorldGameObject, List<ObjectPin>>(CraftTargetReferenceComparer.Instance);
            private readonly Dictionary<object, WorldGameObject> owners =
                new Dictionary<object, WorldGameObject>(NativeReferenceComparer.Instance);
            private int valueCount, objectCount;

            private sealed class ObjectPin
            {
                internal object Target;
                internal FieldInfo[] Fields;
                internal ValuePin[] Values;
                internal Type Type;
                internal NativeKind Kind;
                internal ValuePin[] Members;
                internal bool IsCurrent()
                {
                    if (Target == null || Target.GetType() != Type) return false;
                    if (Kind == NativeKind.Items)
                    {
                        var list = (List<Item>)Target;
                        if (list.Count != Members.Length) return false;
                        for (int i = 0; i < Members.Length; i++) if (!Members[i].IsCurrent(list[i])) return false;
                        return true;
                    }
                    if (Kind == NativeKind.Strings)
                    {
                        var list = (List<string>)Target;
                        if (list.Count != Members.Length) return false;
                        for (int i = 0; i < Members.Length; i++) if (!Members[i].IsCurrent(list[i])) return false;
                        return true;
                    }
                    if (Kind == NativeKind.Floats)
                    {
                        var list = (List<float>)Target;
                        if (list.Count != Members.Length) return false;
                        for (int i = 0; i < Members.Length; i++) if (!Members[i].IsCurrent(list[i])) return false;
                        return true;
                    }
                    if (Fields == null || Values == null || Fields.Length != Values.Length) return false;
                    for (int i = 0; i < Fields.Length; i++) if (!Values[i].IsCurrent(Fields[i].GetValue(Target))) return false;
                    return true;
                }
            }

            private sealed class ValuePin
            {
                internal Type Type;
                internal bool IsNull, IsReference, IsScalar;
                internal object Expected;
                internal bool HasAlternate;
                internal object Alternate;
                internal bool IsCurrent(object value)
                {
                    return Matches(Expected, value) || (HasAlternate && Matches(Alternate, value));
                }

                private bool Matches(object expected, object value)
                {
                    if (IsNull) return value == null;
                    if (value == null || value.GetType() != Type) return false;
                    if (IsReference) return ReferenceEquals(expected, value);
                    if (IsScalar) return SameScalar(expected, value, Type);
                    return false;
                }
            }

            private enum NativeKind { Item, GameRes, Expression, Items, Strings, Floats }

            internal static bool TryCapture(List<CraftBaselineRow> rows, out CraftBaselineNativeContentPins pins)
            {
                pins = new CraftBaselineNativeContentPins();
                if (rows == null) return false;
                try
                {
                    for (int i = 0; i < rows.Count; i++)
                    {
                        CraftBaselineRow row = rows[i];
                        Item[] retained = row.Preservation.CopyRetainedItems();
                        if (retained == null || !pins.CaptureTarget(row.Target, row.Target.data, retained)) return false;
                    }
                    return pins.IsCurrent();
                }
                catch (Exception) { return false; }
            }

            internal bool IsCurrent()
            {
                foreach (var pair in scopes)
                {
                    if (!IsTargetCurrent(pair.Key)) return false;
                }
                return true;
            }

            internal bool IsTargetCurrent(WorldGameObject target)
            {
                if (target == null || !scopes.TryGetValue(target, out var objects) || objects == null)
                    return false;
                for (int i = 0; i < objects.Count; i++) if (!objects[i].IsCurrent()) return false;
                return true;
            }

            /// <summary>
            /// Permit only exact v4 progress and changed visible durability
            /// scalars. Every other field in the active Item/GameRes graph stays
            /// pinned while callbacks run.
            /// </summary>
            internal bool AllowPlannedWrites(WorldGameObject target, CraftStateEntry entry,
                CraftNativePreservation preservation, float expectedProgress)
            {
                if (target == null || entry == null || !IsTargetCurrent(target) ||
                    WgoData == null || ItemParameters == null) return false;
                Item data = WgoData.GetValue(target) as Item;
                GameRes progress = data == null ? null : ItemParameters.GetValue(data) as GameRes;
                if (progress == null ||
                    !SetAlternate(target, progress, "_progress", expectedProgress)) return false;

                if (preservation != null)
                {
                    if (!preservation.TryGetChangedDurabilityStorage(out GameRes current, out GameRes tool))
                        return false;
                    if (current != null && !SetAlternate(target, current, "_durability", entry.CurItemDur))
                        return false;
                    if (tool != null && !SetAlternate(target, tool, "_durability", entry.DurItemDur))
                        return false;
                }
                return IsTargetCurrent(target);
            }

            private bool SetAlternate(WorldGameObject target, object owner, string fieldName, float expected)
            {
                if (!IsTargetCurrent(target) || !scopes.TryGetValue(target, out var objects)) return false;
                for (int objectIndex = 0; objectIndex < objects.Count; objectIndex++)
                {
                    ObjectPin pin = objects[objectIndex];
                    if (!ReferenceEquals(pin.Target, owner) || pin.Fields == null || pin.Values == null) continue;
                    for (int fieldIndex = 0; fieldIndex < pin.Fields.Length; fieldIndex++)
                    {
                        if (!string.Equals(pin.Fields[fieldIndex].Name, fieldName, StringComparison.Ordinal)) continue;
                        ValuePin value = pin.Values[fieldIndex];
                        if (pin.Fields[fieldIndex].FieldType != typeof(float) ||
                            !value.IsScalar || value.Type != typeof(float)) return false;
                        if (value.HasAlternate && !SameScalar(value.Alternate, expected, typeof(float))) return false;
                        value.HasAlternate = true;
                        value.Alternate = expected;
                        return true;
                    }
                }
                return false;
            }

            private bool CaptureTarget(WorldGameObject target, Item data, Item[] retained)
            {
                if (target == null || data == null || retained == null) return false;
                var builder = new ScopeBuilder(this, target);
                if (!builder.Capture(data, 0)) return false;
                for (int i = 0; i < retained.Length; i++) if (!builder.Capture(retained[i], 0)) return false;
                foreach (object item in builder.ByReference.Keys)
                    if (owners.TryGetValue(item, out var prior) && !ReferenceEquals(prior, target)) return false;
                if (scopes.TryGetValue(target, out var previous)) CountScope(previous, -1);
                scopes[target] = builder.Objects;
                foreach (object item in builder.ByReference.Keys) owners[item] = target;
                CountScope(builder.Objects, 1);
                return scopes.Count <= CraftSnapshotCodec.MaxEntries && objectCount <= MaxObjects && valueCount <= MaxValues;
            }

            private void RebuildOwners()
            {
                owners.Clear(); valueCount = objectCount = 0;
                foreach (var pair in scopes)
                {
                    var scope = pair.Value;
                    objectCount += scope.Count;
                    for (int i = 0; i < scope.Count; i++)
                    {
                        owners[scope[i].Target] = pair.Key;
                        valueCount += scope[i].Values?.Length ?? scope[i].Members?.Length ?? 0;
                    }
                }
            }

            // Adds (sign 1) or removes (sign -1) one station's pins from the totals.
            // Recounting every scope after each station made a census quadratic in
            // the station count (tens of millions of steps for a fresh world).
            private void CountScope(List<ObjectPin> scope, int sign)
            {
                for (int i = 0; i < scope.Count; i++)
                {
                    objectCount += sign;
                    valueCount += sign * (scope[i].Values?.Length ?? scope[i].Members?.Length ?? 0);
                }
            }

            private sealed class ScopeBuilder
            {
                private readonly CraftBaselineNativeContentPins owner;
                private readonly WorldGameObject target;
                internal readonly List<ObjectPin> Objects = new List<ObjectPin>();
                internal readonly Dictionary<object, ObjectPin> ByReference = new Dictionary<object, ObjectPin>(NativeReferenceComparer.Instance);
                private readonly HashSet<object> active = new HashSet<object>(NativeReferenceComparer.Instance);
                private int values;
                internal ScopeBuilder(CraftBaselineNativeContentPins owner, WorldGameObject target) { this.owner = owner; this.target = target; }

                internal bool Capture(object value, int depth)
                {
                    if (value == null) return true;
                    if (active.Contains(value) || depth > MaxDepth) return false;
                    if (ByReference.ContainsKey(value)) return true;
                    if (Objects.Count >= MaxObjects || !Classify(value.GetType(), out NativeKind kind, out FieldInfo[] fields)) return false;
                    var pin = new ObjectPin { Target = value, Type = value.GetType(), Kind = kind, Fields = fields };
                    ByReference.Add(value, pin); Objects.Add(pin); active.Add(value);
                    try
                    {
                        if (kind == NativeKind.Items || kind == NativeKind.Strings || kind == NativeKind.Floats)
                        {
                            int count = kind == NativeKind.Items ? ((List<Item>)value).Count :
                                kind == NativeKind.Strings ? ((List<string>)value).Count : ((List<float>)value).Count;
                            if (count > MaxListEntries || !Consume(count)) return false;
                            pin.Members = new ValuePin[count];
                            for (int i = 0; i < count; i++)
                            {
                                object member = kind == NativeKind.Items ? (object)((List<Item>)value)[i] :
                                    kind == NativeKind.Strings ? ((List<string>)value)[i] : ((List<float>)value)[i];
                                if (!CaptureValue(member, depth + 1, out pin.Members[i])) return false;
                            }
                            return true;
                        }
                        pin.Values = new ValuePin[fields.Length];
                        for (int i = 0; i < fields.Length; i++)
                        {
                            if (!Consume(1) || !CaptureValue(fields[i].GetValue(value), depth + 1, out pin.Values[i])) return false;
                        }
                        return true;
                    }
                    finally { active.Remove(value); }
                }

                private bool CaptureValue(object value, int depth, out ValuePin pin)
                {
                    pin = null;
                    if (value == null) { pin = new ValuePin { IsNull = true }; return true; }
                    Type type = value.GetType();
                    if (IsScalar(type)) { pin = new ValuePin { Type = type, Expected = value, IsScalar = true }; return true; }
                    if (!type.IsValueType)
                    {
                        pin = new ValuePin { Type = type, Expected = value, IsReference = true };
                        return Capture(value, depth);
                    }
                    return false;
                }

                private bool Consume(int count)
                {
                    if (count < 0 || values > MaxValues - count) return false;
                    values += count; owner.valueCount += count;
                    return owner.valueCount <= MaxValues;
                }
            }

            private static bool Classify(Type type, out NativeKind kind, out FieldInfo[] fields)
            {
                kind = default(NativeKind); fields = null;
                if (type == typeof(Item))
                {
                    kind = NativeKind.Item;
                    return GetFields(type, ItemFields, out fields) && HasField(fields, "_params", typeof(GameRes)) &&
                        HasField(fields, "inventory", typeof(List<Item>)) && HasField(fields, "secondary_inventory", typeof(List<Item>)) &&
                        HasField(fields, "multiquality_items", typeof(List<string>));
                }
                if (type == typeof(GameRes))
                {
                    kind = NativeKind.GameRes;
                    return GetFields(type, GameResFields, out fields) && HasField(fields, "_res_type", typeof(List<string>)) &&
                        HasField(fields, "_res_v", typeof(List<float>));
                }
                if (type == typeof(SmartExpression)) { kind = NativeKind.Expression; return GetFields(type, ExpressionFields, out fields); }
                if (type == typeof(List<Item>)) { kind = NativeKind.Items; return true; }
                if (type == typeof(List<string>)) { kind = NativeKind.Strings; return true; }
                if (type == typeof(List<float>)) { kind = NativeKind.Floats; return true; }
                return false;
            }

            private static bool GetFields(Type type, string[] names, out FieldInfo[] fields)
            {
                fields = new FieldInfo[names.Length];
                for (int i = 0; i < names.Length; i++)
                {
                    FieldInfo field = type.GetField(names[i], InstanceFields);
                    if (field == null || field.IsStatic) { fields = null; return false; }
                    fields[i] = field;
                }
                return true;
            }

            private static bool HasField(FieldInfo[] fields, string name, Type type)
            {
                if (fields == null) return false;
                for (int i = 0; i < fields.Length; i++) if (fields[i].Name == name) return fields[i].FieldType == type;
                return false;
            }

            private static bool IsScalar(Type type) => type == typeof(string) || type.IsPrimitive || type.IsEnum ||
                type == typeof(decimal) || type == typeof(DateTime) || type == typeof(TimeSpan) || type == typeof(Guid);
            private static bool SameScalar(object left, object right, Type type)
            {
                if (type == typeof(string)) return string.Equals((string)left, (string)right, StringComparison.Ordinal);
                if (type == typeof(float)) return BitConverter.ToInt32(BitConverter.GetBytes((float)left), 0) == BitConverter.ToInt32(BitConverter.GetBytes((float)right), 0);
                if (type == typeof(double)) return BitConverter.ToInt64(BitConverter.GetBytes((double)left), 0) == BitConverter.ToInt64(BitConverter.GetBytes((double)right), 0);
                return left.Equals(right);
            }
        }

        internal sealed class CraftBaselineLifetime
        {
            private const int MaxHistoricalOffers = 4096;
            private readonly CraftSyncContextRoots roots;
            private readonly HashSet<uint> sequences = new HashSet<uint>();
            internal readonly CraftSequenceState Sequences;

            internal CraftBaselineLifetime(CraftSnapshotContext context, CraftSequenceState sequences)
            {
                roots = new CraftSyncContextRoots(context); Sequences = sequences;
            }

            internal bool IsCurrent(CraftSync receiver) => roots.IsCurrent(receiver, Sequences);

            internal bool SameRoots(CraftSnapshotContext context, CraftSequenceState sequences) =>
                ReferenceEquals(Sequences, sequences) && roots.Matches(context, sequences);

            internal bool Remember(uint sequence) => sequences.Add(sequence);
            internal bool Contains(uint sequence) => sequences.Contains(sequence);
            internal bool CanRemember(uint sequence) => sequence == Sequences.NextSequence &&
                !sequences.Contains(sequence) && sequences.Count < MaxHistoricalOffers;

            internal bool Matches(ulong lobby, ulong host, ulong epoch, uint sequence) =>
                roots.Session != null && roots.Session.Role == ActorOperationSessionRole.Host &&
                roots.Session.LobbyId == lobby && roots.Session.HostSteamId == host &&
                roots.Session.Epoch == epoch && sequences.Contains(sequence);

            internal bool MatchesOffer(
                ulong lobby, ulong host, ulong epoch, ulong actor, uint sequence)
            {
                ActorOperationSessionBinding session = roots.Session;
                return session != null && session.Role == ActorOperationSessionRole.Host &&
                    lobby == session.LobbyId && host == session.HostSteamId && epoch == session.Epoch &&
                    actor != session.LocalActorSteamId &&
                    Matches(session.LobbyId, session.HostSteamId, session.Epoch, sequence);
            }

            internal bool IsHostLifetime =>
                roots.Session?.Role == ActorOperationSessionRole.Host;
        }

        private sealed class CraftReceiverBaselineLifetime
        {
            private readonly CraftSyncContextRoots roots;
            private readonly CraftSequenceState sequences;

            internal CraftReceiverBaselineLifetime(CraftSnapshotContext context)
            {
                roots = new CraftSyncContextRoots(context);
                sequences = context.Sequences;
            }

            internal bool IsCurrent(CraftSync receiver) => roots.IsCurrent(receiver, sequences);

            internal bool SameRoots(CraftSnapshotContext context) =>
                roots.Matches(context, sequences);

            internal bool MatchesClientOffer(
                ulong lobby, ulong host, ulong epoch, ulong actor, uint sequence, byte[] payload)
            {
                ActorOperationSessionBinding session = roots.Session;
                return session != null && session.Role == ActorOperationSessionRole.Client &&
                    lobby == session.LobbyId && host == session.HostSteamId && epoch == session.Epoch &&
                    actor == session.LocalActorSteamId &&
                    CraftMessageCodec.TryDecode(payload, out CraftMessage message) &&
                    message.Subtype == CraftSnapshotCodec.SnapshotSubtype &&
                    message.LobbyId == session.LobbyId && message.HostSteamId == session.HostSteamId &&
                    message.Epoch == session.Epoch && message.ActorSteamId == session.HostSteamId &&
                    message.Sequence == sequence;
            }
        }

        private sealed class CraftSyncContextRoots
        {
            private static readonly FieldInfo TransportSession = typeof(SteamP2PManager).GetField(
                "worldEntrySession", BindingFlags.Instance | BindingFlags.NonPublic);
            internal readonly ActorOperationSessionBinding Session;
            private readonly ulong worldGenerationId;
            private readonly CraftSync receiver;
            private readonly object receiverCycle, subscription;
            private readonly MainGame main;
            private readonly GameSave save;
            private readonly WorldGameObject player;
            private readonly Item playerData;
            private readonly object map, logics;
            private readonly World world;
            private readonly Transform root;
            private readonly OnlineCoopManager online;
            private readonly SteamP2PManager transport;
            private readonly SteamLobbyManager lobby;
            private readonly WGORegistry registry;
            private readonly CraftSequenceState sequences;

            internal CraftSyncContextRoots(CraftSnapshotContext context)
            {
                receiver = context.Receiver; receiverCycle = context.Cycle; subscription = context.Subscription;
                Session = context.Session; worldGenerationId = context.WorldGenerationId;
                main = context.Main; save = context.Save; player = context.Player;
                playerData = context.PlayerData; map = context.Map; logics = context.Logics;
                world = context.World; root = context.WorldRoot;
                online = context.Online; transport = context.Transport; lobby = context.Lobby;
                registry = WGORegistry.Instance; sequences = context.Sequences;
            }

            internal bool IsCurrent(CraftSync receiver, CraftSequenceState expectedSequences) =>
                receiver != null && ReferenceEquals(this.receiver, receiver) && ReferenceEquals(CraftSync.Instance, receiver) &&
                ReferenceEquals(receiver.craftSnapshotCycle, receiverCycle) &&
                ReferenceEquals(receiver.StateReceiverSubscriptionCycle, subscription) &&
                ReferenceEquals(retainedCraftSequences, sequences) && ReferenceEquals(sequences, expectedSequences) &&
                sequences.Matches(Session, worldGenerationId) && MainGame.game_started && ReferenceEquals(MainGame.me, main) &&
                ReferenceEquals(main?.save, save) && ReferenceEquals(main?.player, player) &&
                ReferenceEquals(player?.data, playerData) && ReferenceEquals(save?.map, map) &&
                ReferenceEquals(save?.game_logics, logics) && ReferenceEquals(main?.world, world) &&
                ReferenceEquals(main?.world_root, root) &&
                ReferenceEquals(OnlineCoopManager.Instance, online) && online?.IsOnlineCoopEnabled == true &&
                online.IsHost == (Session?.Role == ActorOperationSessionRole.Host) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) && ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                lobby?.IsInLobby == true && lobby.CurrentLobbyID.m_SteamID == Session?.LobbyId &&
                ReferenceEquals(WGORegistry.Instance, registry) &&
                ReferenceEquals(receiver.craftSequenceMirror, sequences) &&
                ReferenceEquals(receiver.stationLeaseRevisions, sequences?.AuthorityIds.StationLeaseRevisions) &&
                transport != null && TransportSession != null &&
                SyncBehaviour.IsCapturedWorldGenerationCurrent(transport, worldGenerationId) &&
                ReferenceEquals(TransportSession.GetValue(transport), Session);

            internal bool Matches(CraftSnapshotContext context, CraftSequenceState expectedSequences) =>
                context != null && ReferenceEquals(expectedSequences, sequences) &&
                ReferenceEquals(context.Receiver, receiver) && ReferenceEquals(context.Cycle, receiverCycle) &&
                ReferenceEquals(context.Subscription, subscription) &&
                ReferenceEquals(context.Main, main) && ReferenceEquals(context.Save, save) &&
                ReferenceEquals(context.Player, player) && ReferenceEquals(context.PlayerData, playerData) &&
                ReferenceEquals(context.Map, map) && ReferenceEquals(context.Logics, logics) &&
                ReferenceEquals(context.World, world) && ReferenceEquals(context.WorldRoot, root) &&
                ReferenceEquals(context.Online, online) &&
                ReferenceEquals(context.Transport, transport) && ReferenceEquals(context.Lobby, lobby) &&
                ReferenceEquals(WGORegistry.Instance, registry) && Session != null &&
                context.Session != null && Session.LobbyId == context.Session.LobbyId &&
                Session.HostSteamId == context.Session.HostSteamId && Session.Epoch == context.Session.Epoch &&
                Session.LocalActorSteamId == context.Session.LocalActorSteamId && Session.Role == context.Session.Role;
        }

        private sealed class CraftTargetReferenceComparer : IEqualityComparer<WorldGameObject>
        {
            internal static readonly CraftTargetReferenceComparer Instance = new CraftTargetReferenceComparer();
            public bool Equals(WorldGameObject left, WorldGameObject right) => ReferenceEquals(left, right);
            public int GetHashCode(WorldGameObject value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        private sealed class NativeReferenceComparer : IEqualityComparer<object>
        {
            internal static readonly NativeReferenceComparer Instance = new NativeReferenceComparer();
            public new bool Equals(object left, object right) => ReferenceEquals(left, right);
            public int GetHashCode(object value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        /// <summary>
        /// Exact host-offer or client-install lifetime for Craft's independent
        /// targeted baseline lane. The token never adopts replacement roots.
        /// </summary>
        internal object ReceiverBaselineLifetimeToken
        {
            get
            {
                CraftSequenceState sequences = retainedCraftSequences;
                CraftBaselineLifetime hostLifetime = sequences?.BaselineLifetime;
                if (hostLifetime != null && hostLifetime.IsHostLifetime &&
                    hostLifetime.IsCurrent(this)) return hostLifetime;
                CraftReceiverBaselineLifetime receiverLifetime = receiverCraftBaselineLifetime;
                return receiverLifetime != null && receiverLifetime.IsCurrent(this)
                    ? receiverLifetime : null;
            }
        }

        internal bool IsReceiverBaselineLifetimePassivelyCurrent(object token)
        {
            if (token is CraftBaselineLifetime hostLifetime)
                return ReferenceEquals(retainedCraftSequences?.BaselineLifetime, hostLifetime) &&
                    hostLifetime.IsHostLifetime && hostLifetime.IsCurrent(this) &&
                    ReferenceEquals(retainedCraftSequences?.BaselineLifetime, hostLifetime);
            if (token is CraftReceiverBaselineLifetime receiverLifetime)
                return ReferenceEquals(receiverCraftBaselineLifetime, receiverLifetime) &&
                    receiverLifetime.IsCurrent(this) &&
                    ReferenceEquals(receiverCraftBaselineLifetime, receiverLifetime);
            return false;
        }

        internal bool IsCraftBaselineOfferPassivelyCurrent(
            ulong lobby, ulong host, ulong epoch, ulong actor, uint sequence,
            byte[] payload, object lifetimeToken)
        {
            var lifetime = lifetimeToken as CraftBaselineLifetime;
            if (lifetime == null || !ReferenceEquals(retainedCraftSequences?.BaselineLifetime, lifetime) ||
                !lifetime.IsHostLifetime || !lifetime.IsCurrent(this) ||
                !CraftMessageCodec.TryDecode(payload, out CraftMessage body))
                return false;
            bool current = lifetime.MatchesOffer(lobby, host, epoch, actor, sequence) &&
                body.Subtype == CraftSnapshotCodec.SnapshotSubtype &&
                body.LobbyId == lobby && body.HostSteamId == host &&
                body.Epoch == epoch && body.ActorSteamId == host && body.Sequence == sequence;
            return current && ReferenceEquals(retainedCraftSequences?.BaselineLifetime, lifetime) &&
                lifetime.IsCurrent(this);
        }

        internal bool IsCraftBaselineAppliedOfferPassivelyCurrent(
            ulong lobby, ulong host, ulong epoch, ulong actor, uint sequence,
            byte[] payload, object lifetimeToken)
        {
            var lifetime = lifetimeToken as CraftReceiverBaselineLifetime;
            return lifetime != null && ReferenceEquals(receiverCraftBaselineLifetime, lifetime) &&
                lifetime.IsCurrent(this) &&
                lifetime.MatchesClientOffer(lobby, host, epoch, actor, sequence, payload) &&
                ReferenceEquals(receiverCraftBaselineLifetime, lifetime) && lifetime.IsCurrent(this);
        }

        private readonly Dictionary<string, float> craftBaselineRefusalLoggedAt = new Dictionary<string, float>();
        private readonly HashSet<long> craftCensusLeftOutLogged = new HashSet<long>();

        /// <summary>Logs, once per object, a station the census leaves out.</summary>
        private void NoteCensusLeftOut(WorldGameObject target)
        {
            NoteCensusLeftOut(target, CraftBaselineSelectionFact.UnprovableIdentityRefusal);
        }

        private void NoteCensusLeftOut(WorldGameObject target, string reason)
        {
            long id;
            try { id = ReferenceEquals(target, null) ? 0L : target.unique_id; }
            catch (Exception) { id = 0L; }
            if (craftCensusLeftOutLogged.Count >= 256 || !craftCensusLeftOutLogged.Add(id)) return;
            CoopMod.Logger.LogInfo("[CraftSync] Craft baseline leaves out " + DescribeCensusObject(target) +
                ": " + reason);
        }

        /// <summary>
        /// Names the step that kept the craft baseline from being offered (at
        /// most once every 5 seconds per step), so a joiner stuck on the craft
        /// lane shows why in the host's log.
        /// </summary>
        private bool CraftBaselineRefused(string step)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (!craftBaselineRefusalLoggedAt.TryGetValue(step, out float last) || now - last >= 5f)
            {
                craftBaselineRefusalLoggedAt[step] = now;
                CoopMod.Logger.LogInfo("[CraftSync] Craft baseline not offered yet: " + step);
            }
            return false;
        }

        private static string DescribeCensusObject(WorldGameObject target)
        {
            try
            {
                if (ReferenceEquals(target, null)) return "no object";
                string id = target.obj_id;
                return "'" + (string.IsNullOrEmpty(id) ? "<empty id>" : id) + "' #" + target.unique_id;
            }
            catch (Exception) { return "unreadable object"; }
        }

        internal bool TryCaptureCraftBaseline(Func<bool> isStillReady, out byte[] payload)
        {
            payload = null;
            if (isStillReady == null || capturingCraftBaseline || applyingCraftBaseline ||
                handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot || maintainingCraftSnapshot ||
                dispatchingCraftSnapshot || isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion ||
                GlobalRemoteApplyActive || !IsStateReceiverReady || !IsOnline ||
                !CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return CraftBaselineRefused("not ready, busy or offline");
            capturingCraftBaseline = true;
            try
            {
                if (!TryCaptureCraftSessionContext(CSteamID.Nil, out var context, authenticate: false) ||
                    !context.Host || context.Session?.Role != ActorOperationSessionRole.Host ||
                    context.Session.LocalActorSteamId != context.Session.HostSteamId ||
                    !TryBaselineReady(isStillReady) || !CraftSnapshotTargets.TryCaptureComplete(out var targets)) return CraftBaselineRefused("no host session context, readiness or complete station targets");
                uint sequence = context.Sequences.NextSequence;
                if (sequence == uint.MaxValue) return CraftBaselineRefused("craft sequence space exhausted");
                if (!TryCaptureCraftBaselineCensus(context, targets, isStillReady, refuseRemoteLeases: true,
                        out var proof, out var entries) || !proof.IsCurrent()) return CraftBaselineRefused("station census refused or changed");
                if (!CraftSnapshotCodec.TryCreate(sequence, entries, out var snapshot) ||
                    !proof.IsCurrent() || !CraftSnapshotCodec.TryEncode(snapshot, out var body) ||
                    body == null || !proof.IsCurrent() ||
                    !CraftMessageCodec.TryEncode(context.Session.LobbyId, context.Session.HostSteamId,
                        context.Session.Epoch, context.Session.LocalActorSteamId, body, out var frozen) ||
                    !proof.IsCurrent()) return CraftBaselineRefused("snapshot encode refused or state changed");
                if (!targets.TryCaptureAcceptedStationTargets(ReadBaselineIncarnationEvidence,
                        out var acceptedStationTargets) || !proof.IsCurrent()) return CraftBaselineRefused("accepted station targets unavailable");

                Func<bool> finalProof = () => !GlobalRemoteApplyActive && proof.IsCurrent() &&
                    TryBaselineReady(isStillReady) && proof.IsCurrent();
                if (!context.Authorize(finalProof, outgoing: true) || !finalProof() ||
                    !context.Transport.TryGetStateReceiverSession(out var liveSession) ||
                    !ReferenceEquals(liveSession, proof.Context.Session) || !finalProof()) return CraftBaselineRefused("authorization or state-receiver session changed");
                CraftBaselineLifetime lifetime = context.Sequences.BaselineLifetime as CraftBaselineLifetime;
                if (lifetime == null || !lifetime.SameRoots(context, context.Sequences) || !lifetime.IsCurrent(this))
                    lifetime = new CraftBaselineLifetime(context, context.Sequences);
                if (lifetime.Contains(sequence) || !lifetime.CanRemember(sequence) ||
                    !lifetime.IsCurrent(this) || !finalProof() || !proof.IsCompleteWorldCurrent() ||
                    context.Sequences.NextSequence != sequence || !context.Sequences.TryAdvance(sequence)) return CraftBaselineRefused("sequence, lifetime or world changed");
                NextSequence = context.Sequences.NextSequence;
                if (!lifetime.Remember(sequence)) return CraftBaselineRefused("baseline lifetime could not remember the sequence");
                context.Sequences.BaselineLifetime = lifetime;
                context.Sequences.AcceptedStationTargets = acceptedStationTargets;
                payload = frozen;
                return true;
            }
            catch (Exception ex)
            {
                WarnCraftSnapshot("Full craft baseline capture deferred: " + ex.Message);
                return false;
            }
            finally { capturingCraftBaseline = false; }
        }

        internal bool IsCraftBaselineOfferCurrent(ulong lobbyId, ulong hostId, ulong epoch, uint sequence)
        {
            CraftSequenceState state = retainedCraftSequences;
            if (state == null || state.NextSequence <= sequence) return false;
            var lifetime = state.BaselineLifetime;
            // Historical offer validity is tied only to the application roots
            // and authority tuple. Ordinary craft progress never revokes it.
            return lifetime != null && lifetime.Sequences == state &&
                lifetime.Matches(lobbyId, hostId, epoch, sequence) &&
                lifetime.IsCurrent(this);
        }

        internal CraftBaselineApplyOutcome TryApplyCraftBaseline(CSteamID sender, byte[] payload,
            Func<bool> isStillReady)
        {
            return TryApplyCraftBaselineCore(sender, payload, 0UL, 0UL, 0UL, 0UL,
                0U, false, isStillReady, out _);
        }

        internal CraftBaselineApplyOutcome TryApplyCraftBaselineOffer(CSteamID sender, byte[] payload,
            ulong lobbyId, ulong hostId, ulong epoch, ulong actorId, uint envelopeSequence,
            Func<bool> isStillReady, out object installedLifetime)
        {
            installedLifetime = null;
            return TryApplyCraftBaselineCore(sender, payload, lobbyId, hostId, epoch,
                actorId, envelopeSequence, true, isStillReady, out installedLifetime);
        }

        private CraftBaselineApplyOutcome TryApplyCraftBaselineCore(CSteamID sender, byte[] payload,
            ulong lobbyId, ulong hostId, ulong epoch, ulong actorId, uint envelopeSequence,
            bool hasEnvelope, Func<bool> isStillReady, out object installedLifetime)
        {
            installedLifetime = null;
            if (sender == CSteamID.Nil || payload == null || isStillReady == null ||
                applyingCraftBaseline || capturingCraftBaseline || capturingCraftSnapshot ||
                handlingCraftSnapshot || handlingCraftEvent || dispatchingCraftSnapshot ||
                maintainingCraftSnapshot || isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion ||
                GlobalRemoteApplyActive || !IsStateReceiverReady || !IsOnline ||
                !CraftMessageCodec.TryDecode(payload, out var message) ||
                message.Subtype != CraftSnapshotCodec.SnapshotSubtype ||
                !CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot) ||
                !CraftSnapshotCodec.TryDecode(message.CopyPayload(), out var snapshot) ||
                snapshot.Sequence != message.Sequence ||
                (hasEnvelope && (lobbyId == 0UL || hostId == 0UL || epoch == 0UL || actorId == 0UL ||
                    message.LobbyId != lobbyId || message.HostSteamId != hostId ||
                    message.Epoch != epoch || message.ActorSteamId != hostId ||
                    message.Sequence != envelopeSequence))) return CraftBaselineApplyOutcome.Deferred;

            byte[] digest;
            try
            {
                using (SHA256 sha = SHA256.Create()) digest = sha.ComputeHash(payload);
            }
            catch (Exception) { return CraftBaselineApplyOutcome.Deferred; }

            if (IsCraftBaselineRecheckEarly(sender, message.Epoch, digest))
                return CraftBaselineApplyOutcome.Deferred;

            applyingCraftBaseline = true;
            bool sequenceAdmitted = false;
            try
            {
                if (!TryCaptureCraftSessionContext(sender, out var context, authenticate: false))
                    return CraftBaselineApplyOutcome.Deferred;
                context.Message = message;
                context.RequiresCraftSnapshotRecordCoverage = true;
                if (!context.Authorize() || !TryBaselineReady(isStillReady) ||
                    !ContextMatchesCraftBaseline(context, message, hasEnvelope, lobbyId, hostId,
                        epoch, actorId, envelopeSequence)) return CraftBaselineApplyOutcome.Deferred;
                if (context.Sequences.TryGetReceivedBaselineDigest(
                        sender.m_SteamID, snapshot.Sequence, out byte[] priorDigest))
                    return SameBaselineDigest(priorDigest, digest)
                        ? CraftBaselineApplyOutcome.Stale : CraftBaselineApplyOutcome.Deferred;
                if (!context.Sequences.CanAccept(sender.m_SteamID, snapshot.Sequence))
                    return CraftBaselineApplyOutcome.Stale;
                if (!context.Sequences.CanRecordReceivedBaseline(sender.m_SteamID, snapshot.Sequence) ||
                    !CraftSnapshotTargets.TryCaptureComplete(out var targets)) return CraftBaselineApplyOutcome.Deferred;
                if (!targets.TryCaptureAcceptedStationTargets(ReadBaselineIncarnationEvidence,
                        out var acceptedStationTargets)) return CraftBaselineApplyOutcome.Deferred;
                CraftReceiverBaselineLifetime receiverLifetime = CaptureCraftReceiverBaselineLifetime(context);
                if (receiverLifetime == null) return CraftBaselineApplyOutcome.Deferred;
                if (!TryCaptureCraftBaselineCensus(context, targets, isStillReady, refuseRemoteLeases: false,
                        out var proof, out _))
                    return DeferredCraftBaseline(snapshot, proof, censusMatched: false);
                bool skipUnmatched = CraftBaselineMismatchGraceElapsed(sender, message.Epoch);
                if (!MatchCraftBaselineCensus(proof, snapshot, skipUnmatched, out var incoming, out bool unmatched))
                {
                    if (unmatched)
                    {
                        NoteCraftBaselineMismatch(sender, message.Epoch);
                        NoteCraftBaselineDeferredOffer(digest);
                    }
                    return DeferredCraftBaseline(snapshot, proof, censusMatched: false);
                }

                if (!TryPrepareCraftBaselineBatch(sender, incoming, context, targets, proof, out var batch) ||
                    !proof.IsCurrent())
                    return DeferredCraftBaseline(snapshot, proof, censusMatched: true);
                if (!context.Sequences.CanAccept(sender.m_SteamID, snapshot.Sequence))
                    return ClassifyCraftBaselineSequence(context.Sequences, sender.m_SteamID,
                        snapshot.Sequence, digest);
                if (!context.Authorize(() => proof.IsCurrent() && TryBaselineReady(isStillReady)) ||
                    !proof.IsCurrent() || !TryBaselineReady(isStillReady) || !proof.IsCurrent())
                    return CraftBaselineApplyOutcome.Deferred;
                if (!context.Sequences.CanAccept(sender.m_SteamID, snapshot.Sequence))
                    return ClassifyCraftBaselineSequence(context.Sequences, sender.m_SteamID,
                        snapshot.Sequence, digest);
                if (!proof.IsCompleteWorldCurrent() ||
                    !context.Sequences.CanRecordReceivedBaseline(sender.m_SteamID, snapshot.Sequence) ||
                    !context.Sequences.RecordReceivedBaseline(sender.m_SteamID, snapshot.Sequence, digest))
                    return CraftBaselineApplyOutcome.Deferred;
                RecordCraftSequence(context, snapshot.Sequence);
                sequenceAdmitted = true;
                var apply = ApplyPreparedCraftBatch(sender, batch);
                if (apply == CraftBatchApplyOutcome.Deferred)
                    return sequenceAdmitted ? CraftBaselineApplyOutcome.Partial : CraftBaselineApplyOutcome.Deferred;
                if (apply == CraftBatchApplyOutcome.Partial) return CraftBaselineApplyOutcome.Partial;
                if (!TryVerifyCraftBaselineReadback(snapshot, incoming, batch, proof, isStillReady) ||
                    !receiverLifetime.IsCurrent(this))
                    return CraftBaselineApplyOutcome.Partial;
                receiverCraftBaselineLifetime = receiverLifetime;
                context.Sequences.AcceptedStationTargets = acceptedStationTargets;
                installedLifetime = receiverLifetime;
                craftBaselineMismatchSince = -1f;
                craftBaselineDeferredDigest = null;
                return CraftBaselineApplyOutcome.Applied;
            }
            catch (Exception ex)
            {
                WarnCraftSnapshot("Full craft baseline application deferred: " + ex.Message);
                return sequenceAdmitted ? CraftBaselineApplyOutcome.Partial : CraftBaselineApplyOutcome.Deferred;
            }
            finally { applyingCraftBaseline = false; }
        }

        // The refusal paths above were silent. One bounded line, under the craft lane's warning bound (at most one
        // per five seconds), says why this peer could not take the offer, so a join that waits for the host's
        // world-object snapshot to name a station's generation is visible. WarnCraftSnapshot takes its line built,
        // so the bound is read first: a deferral it would drop builds no description.
        private CraftBaselineApplyOutcome DeferredCraftBaseline(CraftSnapshot snapshot, CraftBaselineProof proof,
            bool censusMatched)
        {
            if (Time.realtimeSinceStartup >= nextCraftSnapshotWarningAt)
                WarnCraftSnapshot("Full craft baseline application deferred: " +
                    DescribeDeferredBaseline(snapshot, proof, censusMatched));
            return CraftBaselineApplyOutcome.Deferred;
        }

        // Read only after a deferral is decided and only for a line that passes the lane's bound, never on an
        // admission path. At most four rows are named.
        private static string DescribeDeferredBaseline(CraftSnapshot snapshot, CraftBaselineProof proof,
            bool censusMatched)
        {
            try
            {
                if (snapshot == null) return "the offered rows could not be read.";
                List<CraftStateEntry> offered = snapshot.CopyEntries();
                // A creation row is named only when the evidence this peer holds would not admit it: the rule the
                // resolver applies, with the replica that evidence names as the candidate. A row it would admit was
                // refused for another reason, and the cause below says which.
                var waiting = new List<string>();
                int creationRows = 0, refusedRows = 0;
                // How a row clears is said only while a refused row still waits for a host frame. A creation already
                // removed, or already superseded by a newer live generation here, is named with what is held for it
                // and nothing more: no sentence that would have a tester wait for a frame that cannot clear it.
                bool waitsForFrame = false;
                for (int i = 0; i < offered.Count; i++)
                {
                    CraftStateEntry entry = offered[i];
                    if (entry.SpawnIncarnation == 0U) continue;
                    creationRows++;
                    NativeWgoIncarnationEvidence held = ReadBaselineIncarnationEvidence(entry.UniqueId);
                    if (HostCreatedReplicas.AdmitsGeneration(entry.SpawnIncarnation, held, held.InstalledReplica)) continue;
                    if (waiting.Count < DeferredCreationRowsDescribed)
                        waiting.Add("uid=" + entry.UniqueId + " generation=" + entry.SpawnIncarnation +
                            " held=" + (held.HasLiveIncarnation ? held.LiveIncarnation.ToString() : "none") +
                            (held.HasRemovedIncarnation ? " removed=" + held.RemovedIncarnation : string.Empty) +
                            (ReferenceEquals(held.InstalledReplica, null) ? " without an installed replica" : " with an installed replica"));
                    refusedRows++;
                    if (!(held.HasRemovedIncarnation && held.RemovedIncarnation >= entry.SpawnIncarnation) &&
                        !(held.HasLiveIncarnation && held.LiveIncarnation > entry.SpawnIncarnation)) waitsForFrame = true;
                }
                string census = proof == null ? "this peer's census not captured"
                    : proof.Rows.Count + " in this peer's census";
                if (refusedRows > 0)
                    return offered.Count + " rows offered, " + census + "; " + refusedRows + " of " + creationRows +
                        " creation rows not admitted by the evidence held here" +
                        (waitsForFrame
                            ? " (a row applies once a host frame names its generation here and the object under the id is " +
                                "the replica that frame installed)"
                            : string.Empty) +
                        ": " + string.Join("; ", waiting) +
                        (refusedRows > DeferredCreationRowsDescribed
                            ? "; and " + (refusedRows - DeferredCreationRowsDescribed) + " more" : string.Empty);
                string cause = proof == null ? string.Empty
                    : offered.Count != proof.Rows.Count ? "; the census sizes differ"
                    : !censusMatched
                        ? "; a row did not resolve to a station of this peer's census, or that census changed while the rows were matched"
                        : "; every row resolved, and preparing a row's apply was refused";
                if (!censusMatched && proof != null)
                    cause += " (offered rows that name no station here are skipped once the offer has waited " +
                        CraftBaselineMismatchGraceSeconds.ToString("F0") + " s; those stations keep this world's state)";
                return offered.Count + " rows offered, " + census +
                    "; no creation row is refused by the evidence held here" + cause;
            }
            catch (Exception) { return "the offered rows could not be described."; }
        }

        private const int DeferredCreationRowsDescribed = 4;

        private static bool ContextMatchesCraftBaseline(
            CraftSnapshotContext context, CraftMessage message, bool hasEnvelope,
            ulong lobby, ulong host, ulong epoch, ulong actor, uint sequence)
        {
            ActorOperationSessionBinding session = context?.Session;
            return session != null && session.Role == ActorOperationSessionRole.Client &&
                message != null && message.LobbyId == session.LobbyId &&
                message.HostSteamId == session.HostSteamId && message.Epoch == session.Epoch &&
                message.ActorSteamId == session.HostSteamId &&
                (!hasEnvelope || (lobby == session.LobbyId && host == session.HostSteamId &&
                    epoch == session.Epoch && actor == session.LocalActorSteamId &&
                    sequence == message.Sequence));
        }

        private CraftReceiverBaselineLifetime CaptureCraftReceiverBaselineLifetime(
            CraftSnapshotContext context)
        {
            CraftReceiverBaselineLifetime current = receiverCraftBaselineLifetime;
            if (current != null && current.SameRoots(context) && current.IsCurrent(this))
                return current;
            var replacement = new CraftReceiverBaselineLifetime(context);
            return replacement.IsCurrent(this) ? replacement : null;
        }

        private static CraftBaselineApplyOutcome ClassifyCraftBaselineSequence(
            CraftSequenceState sequences, ulong sender, uint sequence, byte[] digest)
        {
            if (sequences.TryGetReceivedBaselineDigest(sender, sequence, out byte[] priorDigest))
                return SameBaselineDigest(priorDigest, digest)
                    ? CraftBaselineApplyOutcome.Stale : CraftBaselineApplyOutcome.Deferred;
            return CraftBaselineApplyOutcome.Stale;
        }

        private static bool SameBaselineDigest(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != 32 || right.Length != 32)
                return false;
            int mismatch = 0;
            for (int index = 0; index < 32; index++) mismatch |= left[index] ^ right[index];
            return mismatch == 0;
        }

        private static bool TryBaselineReady(Func<bool> callback)
        {
            try { return callback != null && callback(); }
            catch (Exception) { return false; }
        }

        private bool TryCaptureCraftBaselineCensus(CraftSnapshotContext context, CraftSnapshotTargets targets,
            Func<bool> ready, bool refuseRemoteLeases, out CraftBaselineProof proof,
            out List<CraftStateEntry> entries)
        {
            proof = null; entries = null;
            if (context == null || targets == null || ready == null || !targets.IsCurrent() ||
                !TryBaselineReady(ready)) return CraftBaselineRefused("census: baseline not ready");
            var captured = new CraftBaselineProof { Context = context, Targets = targets, Ready = ready };
            var selected = new List<CraftBaselineRow>();
            var outgoing = new List<CraftStateEntry>();
            List<WorldGameObject> candidates = targets.CopyCandidates();
            WorldGameObject localPlayer = context.Player;
            var tally = new CraftCensusTally();
            for (int i = 0; i < candidates.Count; i++)
            {
                WorldGameObject target = candidates[i];
                if (!CraftBaselineSelectionFact.TryCapture(target, targets, localPlayer, out var selection,
                        out string selectionRefusal))
                {
                    // A station with no provable world identity is left out of the
                    // census (user decision 2026-12-03). A joiner keeps its own copy
                    // of it, which it received with the world moments before.
                    if (selectionRefusal == CraftBaselineSelectionFact.UnprovableIdentityRefusal)
                    {
                        tally.Unprovable++;
                        NoteCensusLeftOut(target);
                        continue;
                    }
                    return CraftBaselineRefused("census: station selection could not be captured (" +
                        DescribeCensusObject(target) + ": " + selectionRefusal + ")");
                }
                captured.SelectionIndexByTarget.Add(target, captured.Selection.Count);
                captured.SelectionByTarget.Add(target, selection);
                captured.Selection.Add(selection);
                if (!selection.Eligible) continue;
                CraftComponent craft = targets.GetCapturedCraft(target);
                string eligibleReason = selection.EligibleReason;
                if (eligibleReason == CraftBaselineSelectionFact.RetainedStateReason)
                    eligibleReason += ": " + (CraftNativeCapture.NameRetainedCraftField(target, craft) ?? "none now");
                tally.Add(eligibleReason, target);
                if (craft == null || !targets.IsTargetCurrent(target))
                    return CraftBaselineRefused("census: station changed during capture (" +
                        DescribeCensusObject(target) + ")");
                if (selected.Count >= CraftSnapshotCodec.MaxEntries)
                    return CraftBaselineRefused("census: more than " + CraftSnapshotCodec.MaxEntries + " craft stations");
                if (!CraftNativeCapture.TryCapture(target, craft, out var native, out string captureFailure) ||
                    !CraftNativePreservation.TryCapture(target, craft, out var preservation, out captureFailure))
                {
                    if (captureFailure == CraftNativeCapture.CoverageFailure)
                        return CraftBaselineRefused("census: " + captureFailure);
                    // A station whose craft state cannot be read is left out like
                    // one with no provable identity (user decision 2026-12-03): the
                    // joiner keeps the state it received with the world.
                    NoteCensusLeftOut(target, "its craft state could not be read (" + captureFailure + ")");
                    captured.LeftOut.Add(target);
                    continue;
                }
                CraftPolicy policy = CaptureCraftPolicy(target.unique_id);
                if (refuseRemoteLeases && (policy.HasOwner || policy.TerminalHandoff)) return CraftBaselineRefused("census: a station is leased by a player or handing off");
                var row = new CraftBaselineRow
                {
                    Target = target, Craft = craft, Native = native, Preservation = preservation,
                    Policy = policy, Entry = native.CopyEntry()
                };
                row.Entry.SpawnIncarnation = selection.CreationGeneration;
                captured.Rows.Add(row); captured.ByTarget.Add(target, row); selected.Add(row);
                outgoing.Add(row.Entry);
            }
            if (selected.Count > CraftSnapshotCodec.MaxEntries ||
                !captured.IsCompleteWorldCurrent()) return CraftBaselineRefused("census: world changed during capture");
            if (!CraftBaselineNativeContentPins.TryCapture(selected, out var content)) return CraftBaselineRefused("census: native content pins could not be captured");
            captured.Content = content;
            if (!captured.IsCompleteWorldCurrent() || !TryBaselineReady(ready) ||
                !captured.IsCurrent() || !captured.IsCompleteWorldCurrent()) return CraftBaselineRefused("census: proof no longer current after content pins");
            proof = captured; entries = outgoing;
            LogCensusTally(tally, candidates.Count, refuseRemoteLeases);
            return true;
        }

        // Live 12-06 the host's census counted 3573 stations and the joiner's 243 in the same new world. One line
        // per side, at most once a minute, says what each counted and why, so the next session shows the cause.
        private sealed class CraftCensusTally
        {
            internal int Stations, Unprovable;
            internal readonly Dictionary<string, int> Reasons = new Dictionary<string, int>(StringComparer.Ordinal);
            internal readonly Dictionary<string, int> Objects = new Dictionary<string, int>(StringComparer.Ordinal);

            internal void Add(string reason, WorldGameObject target)
            {
                Stations++;
                Count(Reasons, reason ?? "unknown");
                string objectId;
                try { objectId = target.obj_id; }
                catch (Exception) { objectId = null; }
                Count(Objects, string.IsNullOrEmpty(objectId) ? "<empty>" : objectId);
            }

            private static void Count(Dictionary<string, int> counts, string key)
            {
                counts.TryGetValue(key, out int count);
                counts[key] = count + 1;
            }
        }

        private const float CensusTallyIntervalSeconds = 60f;
        private const int CensusTallyObjectsNamed = 8;
        private static float nextCensusTallyAt;

        private static void LogCensusTally(CraftCensusTally tally, int scanned, bool hostOffer)
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < nextCensusTallyAt) return;
                nextCensusTallyAt = now + CensusTallyIntervalSeconds;
                var reasons = new List<KeyValuePair<string, int>>(tally.Reasons);
                reasons.Sort((a, b) => b.Value.CompareTo(a.Value));
                var objects = new List<KeyValuePair<string, int>>(tally.Objects);
                objects.Sort((a, b) => b.Value.CompareTo(a.Value));
                var reasonText = new List<string>(reasons.Count);
                for (int i = 0; i < reasons.Count; i++) reasonText.Add(reasons[i].Value + " " + reasons[i].Key);
                var objectText = new List<string>(CensusTallyObjectsNamed);
                for (int i = 0; i < objects.Count && i < CensusTallyObjectsNamed; i++)
                    objectText.Add("'" + objects[i].Key + "' x" + objects[i].Value);
                CoopMod.Logger.LogInfo("[CraftSync] Craft census (" + (hostOffer ? "host offer" : "joiner") + "): " +
                    scanned + " objects scanned, " + tally.Stations + " stations (" + string.Join(", ", reasonText) +
                    "), " + tally.Unprovable + " left out without a provable identity; " + objects.Count +
                    " object kinds, most common: " + string.Join(", ", objectText));
            }
            catch (Exception) { }
        }

        // User decision 2026-12-06: offered rows that name no station of this census defer the offer as before
        // (the world may still be catching up), but only for a grace period from the first such offer of this
        // host and session; after it they are skipped and those stations keep this world's state, so a census
        // mismatch can no longer fail the join.
        internal const float CraftBaselineMismatchGraceSeconds = 20f;
        private ulong craftBaselineMismatchSender, craftBaselineMismatchEpoch;
        private float craftBaselineMismatchSince = -1f;

        private bool CraftBaselineMismatchGraceElapsed(CSteamID sender, ulong epoch) =>
            craftBaselineMismatchSince >= 0f && craftBaselineMismatchSender == sender.m_SteamID &&
            craftBaselineMismatchEpoch == epoch &&
            Time.realtimeSinceStartup - craftBaselineMismatchSince >= CraftBaselineMismatchGraceSeconds;

        // Live 12-06: one census of a large world took most of a second, and the host offers again every second,
        // so a joiner stalled for the whole grace period. The same offer, while this world's object registry has
        // not changed and the grace has not passed, is deferred again without a new census for a few seconds at a
        // time. A changed world, a different offer or an elapsed grace is checked at once.
        internal const float CraftBaselineRecheckSeconds = 5f;
        private byte[] craftBaselineDeferredDigest;
        private long craftBaselineDeferredRevision;
        private float craftBaselineNextRecheckAt;

        private bool IsCraftBaselineRecheckEarly(CSteamID sender, ulong epoch, byte[] digest)
        {
            WGORegistry registry = WGORegistry.Instance;
            return craftBaselineDeferredDigest != null && digest != null && registry != null &&
                craftBaselineMismatchSince >= 0f && craftBaselineMismatchSender == sender.m_SteamID &&
                craftBaselineMismatchEpoch == epoch && !CraftBaselineMismatchGraceElapsed(sender, epoch) &&
                Time.realtimeSinceStartup < craftBaselineNextRecheckAt &&
                registry.IsCurrentRevision(craftBaselineDeferredRevision) &&
                SameBaselineDigest(craftBaselineDeferredDigest, digest);
        }

        private void NoteCraftBaselineDeferredOffer(byte[] digest)
        {
            WGORegistry registry = WGORegistry.Instance;
            craftBaselineDeferredDigest = registry == null ? null : digest;
            craftBaselineDeferredRevision = registry == null ? 0L : registry.Revision;
            craftBaselineNextRecheckAt = Time.realtimeSinceStartup + CraftBaselineRecheckSeconds;
        }

        private void NoteCraftBaselineMismatch(CSteamID sender, ulong epoch)
        {
            if (craftBaselineMismatchSince >= 0f && craftBaselineMismatchSender == sender.m_SteamID &&
                craftBaselineMismatchEpoch == epoch) return;
            craftBaselineMismatchSender = sender.m_SteamID;
            craftBaselineMismatchEpoch = epoch;
            craftBaselineMismatchSince = Time.realtimeSinceStartup;
        }

        private static bool MatchCraftBaselineCensus(CraftBaselineProof proof, CraftSnapshot snapshot,
            bool skipUnmatched, out List<CraftStateEntry> incoming, out bool unmatched)
        {
            incoming = null;
            unmatched = false;
            if (proof == null || snapshot == null || !proof.IsCurrent()) return false;
            List<CraftStateEntry> offered = snapshot.CopyEntries();
            // The host leaves out stations it cannot identify or read, so the
            // offer may name fewer stations than this census. The two games may
            // also not count the same stations (live 12-06: the host counted 3573,
            // the joiner 243). Once the grace period has passed (skipUnmatched),
            // an offered row that names no station of this census is skipped, and
            // the object it names, if this world has one, keeps the state it has
            // here, like a station the host left out. Before that, such a row
            // defers the offer (unmatched). A creation row this peer cannot place
            // yet always waits for the host frame that names its generation; two
            // rows naming one object refuse the offer.
            var mapped = new HashSet<WorldGameObject>(CraftTargetReferenceComparer.Instance);
            var named = new HashSet<WorldGameObject>(CraftTargetReferenceComparer.Instance);
            var rows = new List<CraftStateEntry>(offered.Count);
            int unreadable = 0, notStation = 0, absent = 0;
            var examples = new List<string>();
            for (int i = 0; i < offered.Count; i++)
            {
                CraftStateEntry entry = offered[i];
                if (!proof.Targets.TryResolveBaseline(entry, ReadBaselineIncarnationEvidence,
                        out WorldGameObject target))
                {
                    if (entry.SpawnIncarnation != 0U) return false;
                    if (!skipUnmatched) { unmatched = true; return false; }
                    absent++;
                    NoteSkippedOfferedRow(examples, entry, "no matching object here");
                    continue;
                }
                if (!named.Add(target)) return false;
                if (proof.LeftOut.Contains(target)) { unreadable++; continue; }
                if (!proof.ByTarget.ContainsKey(target))
                {
                    if (!skipUnmatched) { unmatched = true; return false; }
                    notStation++;
                    NoteSkippedOfferedRow(examples, entry, "not a craft station here");
                    continue;
                }
                if (!proof.IsTargetCurrent(target) || !mapped.Add(target)) return false;
                rows.Add(entry);
            }
            if (mapped.Count + unreadable + notStation + absent != offered.Count) return false;
            if (unreadable > 0)
                CoopMod.Logger.LogInfo("[CraftSync] " + unreadable + " offered craft station(s) could not be " +
                    "read here; they keep this world's state");
            if (notStation + absent > 0)
                CoopMod.Logger.LogInfo("[CraftSync] " + (notStation + absent) + " of " + offered.Count +
                    " offered craft station(s) name no craft station here (" + notStation +
                    " an object that is not a craft station here, " + absent + " no matching object here); " +
                    "they keep this world's state. For example: " + string.Join("; ", examples));
            int kept = mapped.Count != proof.ByTarget.Count ? proof.KeepUnoffered(mapped) : 0;
            if (mapped.Count != proof.ByTarget.Count || !proof.IsCompleteWorldCurrent()) return false;
            if (kept > 0)
                CoopMod.Logger.LogInfo("[CraftSync] The host's craft baseline left out " + kept +
                    " station(s) of this world; they keep the state received with the world");
            incoming = rows;
            return true;
        }

        private const int SkippedOfferedRowsNamed = 4;

        private static void NoteSkippedOfferedRow(List<string> examples, CraftStateEntry entry, string why)
        {
            if (examples.Count < SkippedOfferedRowsNamed)
                examples.Add("'" + entry.ObjId + "' uid=" + entry.UniqueId + " (" + why + ")");
        }

        private bool TryPrepareCraftBaselineBatch(CSteamID sender, IList<CraftStateEntry> entries,
            CraftSnapshotContext context, CraftSnapshotTargets targets, CraftBaselineProof proof,
            out PreparedCraftBatch batch)
        {
            batch = null;
            if (!TryPrepareCraftBatch(sender, entries, context, out batch, targets, proof.IsCurrent,
                    strictBaselineIdentity: true, additionalTargetProof: proof.IsTargetCurrent) || batch == null)
                return false;
            var incomingByTarget = new Dictionary<WorldGameObject, CraftStateEntry>(CraftTargetReferenceComparer.Instance);
            for (int i = 0; i < entries.Count; i++)
            {
                if (!targets.TryResolveBaseline(entries[i], ReadBaselineIncarnationEvidence, out var target) ||
                    incomingByTarget.ContainsKey(target) ||
                    !proof.ByTarget.ContainsKey(target)) return false;
                incomingByTarget.Add(target, entries[i]);
            }
            for (int i = 0; i < batch.Entries.Count; i++)
            {
                PreparedCraftEntry row = batch.Entries[i];
                if (!incomingByTarget.TryGetValue(row.Target, out var entry) || !proof.ByTarget.TryGetValue(row.Target, out var census))
                    return false;
                // Use the census's exact native readback for rows the ordinary
                // policy path would preserve. A matching row needs no replay.
                var before = census.Native.CopyEntry();
                if (CraftBaselineStateEquals(before, entry))
                {
                    row.Apply = false; row.Before = census.Native;
                    continue;
                }
                if (!row.Apply ||
                    !BaselineProjectionCanConverge(before, entry,
                        KeepsLargerProgress(row.Craft, row.Target.unique_id, row.Target)) ||
                    !CanApplyBaselineWithoutLosingCustody(census, before, entry) ||
                    (census.Preservation.HasRichItemCustody && row.Preservation == null))
                    return false;
                row.Before = census.Native;
                if (row.Preservation != null && !row.Preservation.IsCurrent()) return false;
            }
            batch.AdditionalProof = proof.IsCurrent;
            batch.BeforeEntryApply = row => proof.BeginApply(proof.ByTarget[row.Target], row);
            batch.AfterEntryApply = row => proof.EndApply(proof.ByTarget[row.Target]);
            return proof.IsCurrent() && batch.IsCurrent(true);
        }

        private static bool CanApplyBaselineWithoutLosingCustody(CraftBaselineRow census,
            CraftStateEntry before, CraftStateEntry incoming)
        {
            if (census.Preservation == null || !census.Preservation.IsCurrent()) return false;
            if (census.Preservation.HasRichItemCustody)
                return CraftNativeProjection.CanPreserveSerializedState(before, incoming) &&
                    census.Preservation.MatchesItemPresence(incoming);
            // v4 does not carry rich Item values or consumed materials. With no
            // existing custody, only an idle, item-empty projection can use the
            // native deserializer without inventing custody or replaying work.
            return !before.IsCrafting && !incoming.IsCrafting &&
                string.IsNullOrEmpty(before.CurItemId) && string.IsNullOrEmpty(before.DurItemId) &&
                string.IsNullOrEmpty(incoming.CurItemId) && string.IsNullOrEmpty(incoming.DurItemId);
        }

        private static bool BaselineProjectionCanConverge(CraftStateEntry before, CraftStateEntry incoming,
            bool keepsLargerProgress)
        {
            if (before == null || incoming == null) return false;
            bool sameActive = before.IsCrafting && incoming.IsCrafting &&
                !string.IsNullOrEmpty(before.CurrentCraftId) &&
                string.Equals(before.CurrentCraftId, incoming.CurrentCraftId, StringComparison.Ordinal);
            float progress = sameActive && keepsLargerProgress
                ? Mathf.Max(before.Progress, incoming.Progress) : incoming.Progress;
            CraftStateEntry expected = CraftNativeProjection.Expected(before, incoming, Mathf.Clamp01(progress));
            return CraftBaselineStateEquals(expected, incoming);
        }

        private static bool CraftBaselineStateEquals(CraftStateEntry actual, CraftStateEntry offered)
        {
            if (actual == null || offered == null) return false;
            // Station identity, the creation generation included, is settled by the resolver
            // before this comparison; the fingerprints compare craft content only.
            var normalized = CraftSnapshot.CloneEntry(offered);
            normalized.UniqueId = actual.UniqueId; normalized.ObjId = actual.ObjId; normalized.CustomTag = actual.CustomTag;
            normalized.PosX = actual.PosX; normalized.PosY = actual.PosY; normalized.PosZ = actual.PosZ;
            normalized.SpawnIncarnation = actual.SpawnIncarnation;
            return CraftSnapshotCodec.TryCreate(0, new[] { actual }, out var left) &&
                CraftSnapshotCodec.TryCreate(0, new[] { normalized }, out var right) &&
                string.Equals(CraftSnapshotCodec.ContentFingerprint(left), CraftSnapshotCodec.ContentFingerprint(right), StringComparison.Ordinal);
        }

        private bool TryVerifyCraftBaselineReadback(CraftSnapshot snapshot, IList<CraftStateEntry> incoming,
            PreparedCraftBatch batch, CraftBaselineProof proof, Func<bool> ready)
        {
            if (snapshot == null || incoming == null || batch == null || proof == null || !batch.IsCurrent(true) ||
                !TryBaselineReady(ready) || !proof.IsCurrent()) return false;
            var entryByTarget = new Dictionary<WorldGameObject, CraftStateEntry>(CraftTargetReferenceComparer.Instance);
            for (int i = 0; i < batch.Entries.Count; i++) entryByTarget[batch.Entries[i].Target] = batch.Entries[i].Entry;
            if (entryByTarget.Count != proof.ByTarget.Count) return false;
            foreach (var pair in proof.ByTarget)
            {
                if (!entryByTarget.TryGetValue(pair.Key, out var entry) ||
                    !CraftNativeCapture.TryCapture(pair.Key, pair.Value.Craft, out var readback) ||
                    !CraftBaselineStateEquals(readback.CopyEntry(), entry) || !readback.IsCurrent() ||
                    !pair.Value.Preservation.IsCurrent()) return false;
            }
            if (!CraftSnapshotTargets.TryCaptureComplete(out var finalTargets) || !finalTargets.IsCurrent()) return false;
            var finalCandidates = finalTargets.CopyCandidates();
            var finalEligible = new HashSet<WorldGameObject>(CraftTargetReferenceComparer.Instance);
            for (int i = 0; i < finalCandidates.Count; i++)
            {
                if (!CraftBaselineSelectionFact.TryCapture(finalCandidates[i], finalTargets,
                        batch.Context.Player, out var fact, out string refusal))
                {
                    // Left out of the census as well, so it is not part of the baseline.
                    if (refusal == CraftBaselineSelectionFact.UnprovableIdentityRefusal) continue;
                    return false;
                }
                if (fact.Eligible) finalEligible.Add(finalCandidates[i]);
            }
            if (finalEligible.Count != proof.ByTarget.Count + proof.KeptAsReceived.Count + proof.LeftOut.Count) return false;
            foreach (WorldGameObject target in proof.ByTarget.Keys) if (!finalEligible.Contains(target)) return false;
            foreach (WorldGameObject target in proof.KeptAsReceived) if (!finalEligible.Contains(target)) return false;
            foreach (WorldGameObject target in proof.LeftOut) if (!finalEligible.Contains(target)) return false;
            if (!finalTargets.IsCompleteWorldCurrent() || !finalTargets.IsCurrent() ||
                !batch.IsCurrent(true) || !proof.Content.IsCurrent() ||
                !TryBaselineReady(ready) || !proof.IsCompleteWorldCurrent() || !proof.Content.IsCurrent()) return false;
            // No callbacks separate the full readback from durable sequence
            // admission; successful offers remain historical across gameplay.
            return true;
        }

    }
}
