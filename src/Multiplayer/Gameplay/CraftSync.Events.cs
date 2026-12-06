using System;
using System.Collections;
using System.Reflection;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        // Unlike live component getters, this proof never initializes a native
        // station while checking whether callback work still belongs to it.
        internal sealed class CraftEventTarget
        {
            private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
            private static readonly FieldInfo ManagerField = typeof(WorldGameObject).GetField("_components_manager", Fields);
            private static readonly FieldInfo MapField = typeof(ComponentsManager).GetField("_components", Fields);
            private static readonly FieldInfo OwnerField = FindField(typeof(CraftComponent), "_wgo");

            internal CraftSnapshotContext Context;
            internal WorldGameObject Wgo;
            internal CraftComponent Craft;
            internal long UniqueId;
            private object manager, componentMap;
            private string objectId, tag;
            private Transform transform;
            private GameObject gameObject;
            private Vector3 position;
            private Item data;
            private ObjectDefinition definition;
            private bool dynamic, removing;
            private NativeWgoIncarnationEvidence incarnation;
            private bool invalid;

            private static FieldInfo FindField(Type type, string name)
            {
                for (; type != null; type = type.BaseType)
                {
                    FieldInfo field = type.GetField(name, Fields | BindingFlags.DeclaredOnly);
                    if (field != null) return field;
                }
                return null;
            }

            internal static bool TryCapture(CraftSnapshotContext context, WorldGameObject wgo,
                CraftComponent craft, out CraftEventTarget target)
            {
                target = null;
                try
                {
                    if (context == null || !context.IsCurrent() || wgo == null || ManagerField == null ||
                        MapField == null || OwnerField == null) return false;
                    var proof = new CraftEventTarget
                    {
                        Context = context, Wgo = wgo, Craft = craft, UniqueId = wgo.unique_id,
                        incarnation = ReadBaselineIncarnationEvidence(wgo.unique_id),
                        objectId = wgo.obj_id, tag = wgo.custom_tag,
                        data = wgo.data, definition = wgo.obj_def,
                        dynamic = wgo.obj_def?.dynamic_mob == true,
                        removing = wgo.is_removing,
                        transform = wgo.transform, gameObject = wgo.gameObject,
                        manager = ManagerField.GetValue(wgo)
                    };
                    if (proof.transform != null) proof.position = proof.transform.position;
                    proof.componentMap = proof.manager == null ? null : MapField.GetValue(proof.manager);
                    if (!proof.IsCurrent()) return false;
                    target = proof;
                    return true;
                }
                catch (Exception) { return false; }
            }

            internal bool IsCurrent(bool allowRemoved = false)
            {
                return IsCurrent(allowRemoved, null, null, false, out _, false);
            }

            internal bool IsLifetimeCurrent() => IsCurrent(false, null, null, false, out _, false, false);

            // Whether this earlier capture and a current one name the same
            // station: the same object, craft component, session, object id
            // and definition. This capture's own native proof need not still
            // hold, so a station hold survives the host's install of an
            // inventory snapshot (a new data root), while an in-place
            // replacement (another object id) or a new object ends it.
            internal bool NamesSameStation(CraftEventTarget current) =>
                current != null && current.IsCurrent() && Context != null &&
                ReferenceEquals(Wgo, current.Wgo) && ReferenceEquals(Craft, current.Craft) &&
                ReferenceEquals(Context.Session, current.Context.Session) &&
                objectId == current.objectId && ReferenceEquals(definition, current.definition);

            // Only the autopsy adapter calls this after an authenticated native
            // inventory replacement was proven to preserve the selected corpse.
            // Every other event proof retains its immutable Item-root binding.
            internal bool TryAdoptAutopsyInventoryRefresh(Item before, Item after)
            {
                if (invalid || !ReferenceEquals(data, before) || after == null || Wgo == null ||
                    !ReferenceEquals(Wgo.data, after)) return false;
                data = after;
                return IsCurrent();
            }

            internal bool IsCurrentForCompletion(string replacementId, ObjectDefinition replacementDefinition,
                bool replacementDynamic, out bool changedIdentity)
            {
                return IsCurrent(true, replacementId, replacementDefinition, replacementDynamic, out changedIdentity, false);
            }

            // Only used while preparing the exact completion transition; it
            // cannot authorize publication or a native final-state write.
            internal bool IsCompletionOwnerCurrent() => IsCurrent(true, null, null, false, out _, true);

            private bool IsCurrent(bool allowRemoved, string replacementId, ObjectDefinition replacementDefinition,
                bool replacementDynamic, out bool changedIdentity, bool ownerOnly, bool requireRecordCoverage = true)
            {
                changedIdentity = false;
                if (invalid) return false;
                try
                {
                    bool originalIdentity = !ReferenceEquals(Wgo, null) && Wgo.obj_id == objectId &&
                        ReferenceEquals(Wgo.obj_def, definition) && (definition?.dynamic_mob == true) == dynamic;
                    changedIdentity = !originalIdentity && !string.IsNullOrEmpty(replacementId) &&
                        replacementId != "0" && replacementDefinition != null &&
                        Wgo != null && !Wgo.is_removed && Wgo.obj_id == replacementId &&
                        ReferenceEquals(Wgo.obj_def, replacementDefinition) && replacementDefinition.id == replacementId &&
                        replacementDefinition.dynamic_mob == replacementDynamic;
                    bool contextCurrent = requireRecordCoverage ? Context.IsCurrent() : Context.IsLifetimeCurrent();
                    NativeWgoIncarnationEvidence currentIncarnation = ReadBaselineIncarnationEvidence(UniqueId);
                    bool current = contextCurrent && !ReferenceEquals(Wgo, null) &&
                        ((Wgo != null && !Wgo.is_removed) || (allowRemoved && Wgo.is_removed)) &&
                        Wgo.is_removing == removing && Wgo.unique_id == UniqueId && Wgo.custom_tag == tag &&
                        SameIncarnation(incarnation, currentIncarnation) &&
                        (ownerOnly || originalIdentity || changedIdentity) && ReferenceEquals(Wgo.data, data) &&
                        ReferenceEquals(ManagerField.GetValue(Wgo), manager) &&
                        (manager == null || ReferenceEquals(((ComponentsManager)manager).wgo, Wgo)) &&
                        ReferenceEquals(manager == null ? null : MapField.GetValue(manager), componentMap) &&
                        (Craft == null || ReferenceEquals(OwnerField.GetValue(Craft), Wgo));
                    if (current && !Wgo.is_removed)
                        current = transform != null && gameObject != null &&
                            ReferenceEquals(Wgo.transform, transform) && ReferenceEquals(Wgo.gameObject, gameObject) &&
                            transform.position.x.Equals(position.x) && transform.position.y.Equals(position.y) &&
                            transform.position.z.Equals(position.z);
                    if (current && Craft != null)
                    {
                        var map = componentMap as IDictionary;
                        current = map != null && ReferenceEquals(map[typeof(CraftComponent)], Craft);
                    }
                    if (!current) invalid = true;
                    return current;
                }
                catch (Exception) { invalid = true; return false; }
            }

            // No live generation recorded and the base generation are the same saved object; see
            // CraftAcceptedStationTargets.SameIncarnation (live 12-04, the autopsy table).
            private static bool SameIncarnation(NativeWgoIncarnationEvidence left,
                NativeWgoIncarnationEvidence right) =>
                (left.HasLiveIncarnation ? left.LiveIncarnation : 1U) ==
                    (right.HasLiveIncarnation ? right.LiveIncarnation : 1U) &&
                left.HasRemovedIncarnation == right.HasRemovedIncarnation &&
                left.RemovedIncarnation == right.RemovedIncarnation;
        }

        // Native ProcessFinishedCraft can replace the station in-place before
        // its postfix. Only its pre-captured change_wgo recipe may cross that
        // identity boundary; ordinary event proofs still reject replacement.
        private sealed class CraftCompletionTransition
        {
            private CraftEventTarget target;
            private CraftDefinition craft;
            private string craftId, template, replacementId;
            private ObjectDefinition replacementDefinition;
            private bool replacementDynamic, invalid, prepared;

            internal static bool TryCapture(CraftEventTarget target, CraftDefinition craft,
                out CraftCompletionTransition transition)
            {
                transition = null;
                try { return TryCaptureCore(target, craft, out transition); }
                catch (Exception) { return false; }
            }

            private static bool TryCaptureCore(CraftEventTarget target, CraftDefinition craft,
                out CraftCompletionTransition transition)
            {
                transition = null;
                if (craft == null || !target.IsCurrent()) return false;
                var candidate = new CraftCompletionTransition
                {
                    target = target, craft = craft, craftId = craft.id,
                    template = craft.change_wgo ?? string.Empty
                };
                if (!candidate.IsCaptureCurrent()) return false;
                bool parameterized = candidate.template.IndexOf('{') >= 0;
                if (candidate.template.Length > 1024) return false;
                // Native outputs/end scripts may update a parameter before
                // ReplaceWithObject expands it. Resolve these at the postfix,
                // against the original Item and the observed post-native target.
                if (!string.IsNullOrEmpty(candidate.template) && !parameterized)
                {
                    if (!candidate.TryExpandReplacement(candidate.IsCaptureCurrent, out candidate.replacementId)) return false;
                    if (candidate.replacementId != "0")
                    {
                        var balance = GameBalance.me;
                        if (!candidate.IsCaptureCurrent()) return false;
                        candidate.replacementDefinition = balance?.GetDataOrNull<ObjectDefinition>(candidate.replacementId);
                        if (!candidate.IsCaptureCurrent() || !ReferenceEquals(GameBalance.me, balance) ||
                            !candidate.IsCaptureCurrent() || candidate.replacementDefinition == null ||
                            candidate.replacementDefinition.id != candidate.replacementId) return false;
                        candidate.replacementDynamic = candidate.replacementDefinition.dynamic_mob;
                    }
                }
                if (!candidate.IsCaptureCurrent()) return false;
                candidate.prepared = !parameterized;
                transition = candidate;
                return true;
            }

            private bool IsCaptureCurrent() => target.IsCurrent() &&
                ReferenceEquals(target.Craft.current_craft, craft) && craft.id == craftId &&
                (craft.change_wgo ?? string.Empty) == template;

            private bool TryExpandReplacement(Func<bool> isCurrent, out string expanded)
            {
                expanded = template;
                // Native replacement substitutes the rightmost {parameter}
                // first. Bound both expansion work and text before each native
                // parameter read; malformed metadata cannot spin indefinitely.
                for (int count = 0; count < 32; count++)
                {
                    if (!isCurrent() || string.IsNullOrEmpty(expanded) || expanded.Length > 1024) return false;
                    int open = expanded.LastIndexOf('{');
                    if (open < 0) return expanded.IndexOf('}') < 0;
                    int close = expanded.IndexOf('}', open + 1);
                    if (close <= open + 1) return false;
                    string value = target.Wgo.data.GetParamAsString(expanded.Substring(open + 1, close - open - 1));
                    if (!isCurrent() || value == null || value.Length > 1024 ||
                        expanded.Length - (close - open + 1) + value.Length > 1024) return false;
                    expanded = expanded.Substring(0, open) + value + expanded.Substring(close + 1);
                }
                return isCurrent() && !string.IsNullOrEmpty(expanded) && expanded.Length <= 1024 &&
                    expanded.IndexOf('{') < 0 && expanded.IndexOf('}') < 0;
            }

            internal bool PrepareForCompletion()
            {
                try { return PrepareForCompletionCore(); }
                catch (Exception) { invalid = true; return false; }
            }

            private bool PrepareForCompletionCore()
            {
                if (invalid) return false;
                if (prepared) return true;
                if (!target.IsCompletionOwnerCurrent()) { invalid = true; return false; }
                string observedId = target.Wgo.obj_id;
                ObjectDefinition observedDefinition = target.Wgo.obj_def;
                bool observedDynamic = observedDefinition?.dynamic_mob == true;
                Func<bool> current = () => target.IsCompletionOwnerCurrent() && craft != null &&
                    craft.id == craftId && (craft.change_wgo ?? string.Empty) == template &&
                    target.Wgo.obj_id == observedId && ReferenceEquals(target.Wgo.obj_def, observedDefinition) &&
                    (observedDefinition?.dynamic_mob == true) == observedDynamic;
                if (!TryExpandReplacement(current, out replacementId)) { invalid = true; return false; }
                if (replacementId != "0")
                {
                    var balance = GameBalance.me;
                    if (!current()) { invalid = true; return false; }
                    replacementDefinition = balance?.GetDataOrNull<ObjectDefinition>(replacementId);
                    if (!current() || !ReferenceEquals(GameBalance.me, balance) || !current() ||
                        replacementDefinition == null || replacementDefinition.id != replacementId)
                    { invalid = true; return false; }
                    replacementDynamic = replacementDefinition.dynamic_mob;
                }
                prepared = true;
                return IsCurrent(out _);
            }

            internal bool IsCurrent(out bool changedIdentity)
            {
                changedIdentity = false;
                if (invalid || !prepared) return false;
                bool current = craft != null && craft.id == craftId && (craft.change_wgo ?? string.Empty) == template &&
                    target.IsCurrentForCompletion(replacementId, replacementDefinition, replacementDynamic, out changedIdentity);
                if (!current) invalid = true;
                return current;
            }
        }

        private bool TryCaptureCraftEventTarget(CraftComponent craft, out CraftEventTarget target)
        {
            target = null;
            if (!TryCaptureCraftSessionContext(CSteamID.Nil, out var context, authenticate: false) || craft == null) return false;
            WorldGameObject wgo = craft.wgo;
            if (!context.IsCurrent() || !CraftEventTarget.TryCapture(context, wgo, craft, out var proof) ||
                !context.Authorize(() => proof.IsCurrent(), outgoing: true)) return false;
            target = proof;
            return true;
        }

        private bool TryResolveCraftEventTarget(CraftSnapshotContext context, CraftStateEntry identity,
            out WorldGameObject wgo, out CraftComponent craft, out CraftEventTarget target)
        {
            wgo = null;
            craft = null;
            target = null;
            if (!context.IsCurrent()) return false;
            wgo = ResolveWGO(identity, context.IsCurrent, context.Sequences?.AcceptedStationTargets);
            if (!context.IsCurrent()) return false;
            // Completion bookkeeping permits a removed replacement station;
            // there is no native final-state write when it cannot be resolved.
            if (wgo == null) return true;
            if (!CraftEventTarget.TryCapture(context, wgo, null, out var identityProof)) return false;
            var components = wgo.components;
            if (!identityProof.IsCurrent()) return false;
            craft = components?.craft;
            return identityProof.IsCurrent() && CraftEventTarget.TryCapture(context, wgo, craft, out target);
        }

        private static bool EventIsCurrent(CraftSnapshotContext context, CraftEventTarget target) =>
            context.IsCurrent() && (target == null || target.IsCurrent());

        private static bool EventLifetimeIsCurrent(CraftSnapshotContext context, CraftEventTarget target) =>
            context.IsLifetimeCurrent() && (target == null || target.IsLifetimeCurrent());
    }
}
