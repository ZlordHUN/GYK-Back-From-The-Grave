using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        private static readonly BindingFlags AutopsyFields = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo AutopsyStation = typeof(AutopsyGUI).GetField("_autopti_obj", AutopsyFields);
        private static readonly FieldInfo AutopsyBody = typeof(AutopsyGUI).GetField("_body", AutopsyFields);
        private static readonly MethodInfo AutopsyRecipe = typeof(AutopsyGUI).GetMethod("GetExtractCraftDefinition", AutopsyFields);
        private static readonly MethodInfo AutopsyRemove = typeof(AutopsyGUI).GetMethod("RemoveBodyPartFromBody", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly FieldInfo AutopsyCurrentItem = typeof(CraftComponent).GetField("_current_item", AutopsyFields);
        private AutopsyIntent activeAutopsy;
        private readonly Dictionary<long, AutopsyInventoryOwner> autopsyInventoryOwners = new Dictionary<long, AutopsyInventoryOwner>();
        private static int autopsyMutationDepth;
        private float nextAutopsyDiagnosticAt, nextAutopsyFeedbackAt;
        internal static bool IsApplyingAutopsyExtraction => autopsyMutationDepth > 0;

        // Phase D d-save1b2: the host's part-move receipts. Running is written before the part leaves the body and Applied
        // after its craft starts. An unbound Running hook refuses the move (fail closed).
        private static Func<ulong, byte[], ulong, bool> autopsyRunningReceipt;
        private static Func<ulong, byte[], ulong, bool> autopsyAppliedReceipt;
        private static Func<ulong, byte[], ulong, bool> autopsyAbandonedReceipt;

        internal static void BindAutopsyPartReceipts(Func<ulong, byte[], ulong, bool> running,
            Func<ulong, byte[], ulong, bool> applied, Func<ulong, byte[], ulong, bool> abandoned)
        {
            autopsyRunningReceipt = running;
            autopsyAppliedReceipt = applied;
            autopsyAbandonedReceipt = abandoned;
        }

        // The part's digest in its body: recipe, part id, value and native position (identical parts differ by
        // position), plus the body's part layout before the move. Bodies carry no unique ID, and the receipt key is the
        // table's, so without the layout every body on one table shared the same keys and the second body's parts were
        // refused as already moved. The bound world load's id comes last (user decision 2026-12-04): a cut made before
        // the game closed without saving is discarded with that progress, so after the save is loaded again the
        // restored part can be cut again (live 12-04: the host was refused that cut for good).
        private static byte[] AutopsyPartDigest(string recipeId, string partId, int value, int index, string bodyLayout)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(
                    (recipeId ?? string.Empty) + "|" + (partId ?? string.Empty) + "|" + value + "|" + index +
                    "|" + (bodyLayout ?? string.Empty) + "|" +
                    Persistence.CampaignProtectiveRecords.BoundLoadId.ToString("N")));
        }

        // The body's item tree as ids and counts, in native order. Float parameters (durability decays over time)
        // are left out so the same body names the same move for as long as one world stays loaded.
        // Different bodies differ in their organ variants and remaining parts.
        private static string AutopsyBodyLayout(Item body)
        {
            var text = new System.Text.StringBuilder(256);
            AppendAutopsyLayout(text, body, 0);
            return text.ToString();
        }

        private static void AppendAutopsyLayout(System.Text.StringBuilder text, Item item, int depth)
        {
            if (item == null) { text.Append("~;"); return; }
            text.Append(item.id ?? string.Empty).Append(',').Append(item.value);
            if (item.inventory != null && item.inventory.Count > 0 && depth < 4)
            {
                text.Append('{');
                foreach (Item child in item.inventory) AppendAutopsyLayout(text, child, depth + 1);
                text.Append('}');
            }
            text.Append(';');
        }

        // The table's unique ID and the part digest (which names the body by its layout) name the part move.
        private static bool AutopsyReceiptWritten(Func<ulong, byte[], ulong, bool> receipt, AutopsyIntent intent, byte[] digest)
        {
            if (receipt == null || intent?.Target == null || digest == null) return false;
            ulong body = unchecked((ulong)intent.Target.UniqueId);
            return receipt(body, digest, body);
        }

        private sealed class AutopsyIntent
        {
            internal AutopsyGUI Gui;
            internal CraftEventTarget Target;
            internal Item Body;
            internal AutopsyBodySnapshot Snapshot;
            internal CraftDefinition Recipe;
            internal string RecipeId, PartId;
            internal int Group, Child;
            internal bool Waiting, Executing;
            internal float RequestedAt;
            internal PendingLeaseRequest Pending;
        }

        private sealed class AutopsyInventoryOwner
        {
            internal CraftEventTarget Target;
            internal CraftDefinition Recipe;
            internal ClientLease Lease;
            internal uint Revision;
            internal bool HasRevision, Starting;
        }

        private bool AutopsyInventoryOwnerCurrent(AutopsyInventoryOwner owner)
        {
            var target = owner.Target;
            if (!target.IsCurrent() || !locallyOwnedCrafts.Contains(target.UniqueId) ||
                remoteCraftAuthority.ContainsKey(target.UniqueId)) return false;
            if (target.Context.Host)
            {
                bool hasRevision = stationLeaseRevisions.TryGetValue(target.UniqueId, out uint revision);
                if (hasRevision != owner.HasRevision || revision != owner.Revision) return false;
            }
            else if (!clientStationLeases.TryGetValue(target.UniqueId, out var lease) ||
                !ReferenceEquals(lease, owner.Lease) || lease.Revision != owner.Revision ||
                Time.realtimeSinceStartup >= lease.ExpiresAt) return false;
            if (owner.Starting)
                return activeAutopsy?.Executing == true && ReferenceEquals(activeAutopsy.Target, target);
            if (target.Craft.is_crafting && ReferenceEquals(target.Craft.current_craft, owner.Recipe)) return true;
            if (localCraftEnds.TryGetValue(target.Craft, out var ending) &&
                ending.Root.Eligible && IsCraftEndOwnerCurrent(ending)) return true;
            return pendingCraftWorkReleases.TryGetValue(target.UniqueId, out var pending) &&
                pending.Terminal && ReferenceEquals(pending.Target.Wgo, target.Wgo) &&
                ReferenceEquals(pending.Target.Craft, target.Craft) && IsCraftWorkReleaseCurrent(pending);
        }

        // Inventory snapshots use a separate lane from craft ownership. A late
        // pre-extraction corpse row must not reinsert a part into a locally owned
        // active job (on either host or client), nor invalidate its terminal proof.
        // This is exact local-job custody, not a general campaign inventory lock.
        internal bool ShouldPreserveAutopsyInventory(WorldGameObject station)
        {
            if (station == null || !autopsyInventoryOwners.TryGetValue(station.unique_id, out var owner)) return false;
            if (ReferenceEquals(owner.Target.Wgo, station) && AutopsyInventoryOwnerCurrent(owner)) return true;
            autopsyInventoryOwners.Remove(station.unique_id);
            return false;
        }

        private bool TryPrepareAutopsyInventoryOwner(AutopsyIntent intent, out AutopsyInventoryOwner owner)
        {
            owner = null;
            foreach (var id in new List<long>(autopsyInventoryOwners.Keys))
                if (!AutopsyInventoryOwnerCurrent(autopsyInventoryOwners[id])) autopsyInventoryOwners.Remove(id);
            if (autopsyInventoryOwners.Count >= 128 && !autopsyInventoryOwners.ContainsKey(intent.Target.UniqueId)) return false;
            var prepared = new AutopsyInventoryOwner { Target = intent.Target, Recipe = intent.Recipe, Starting = true };
            prepared.HasRevision = stationLeaseRevisions.TryGetValue(intent.Target.UniqueId, out prepared.Revision);
            if (!intent.Target.Context.Host)
            {
                if (!clientStationLeases.TryGetValue(intent.Target.UniqueId, out prepared.Lease)) return false;
                prepared.Revision = prepared.Lease.Revision;
            }
            if (!AutopsyInventoryOwnerCurrent(prepared)) return false;
            owner = prepared;
            autopsyInventoryOwners[intent.Target.UniqueId] = owner;
            return true;
        }

        internal sealed class AutopsyInventoryRefresh
        {
            internal object Intent;
            internal Item Before, After, Body;
            internal object PendingWork;
        }

        private void CapturePendingAutopsyWork(PendingLeaseRequest pending)
        {
            var target = pending.Target;
            var recipe = target.Craft.current_craft;
            if (!target.Wgo.is_autopsy_table || !target.Craft.is_crafting || recipe == null ||
                !recipe.IsBodyPartExtractionCraft() || recipe.is_auto || !target.IsCurrent() ||
                !AutopsyBodySnapshot.TryCapture(CurrentAutopsyBody(target.Wgo.data), out var body)) return;
            pending.AutopsyBody = body;
            pending.AutopsyRecipe = recipe;
        }

        private bool PendingAutopsyWorkCurrent(PendingLeaseRequest pending) =>
            pending?.AutopsyBody != null && pending.Target.IsCurrent() &&
            pendingLeaseRequests.TryGetValue(pending.Target.UniqueId, out var current) && ReferenceEquals(current, pending) &&
            Time.realtimeSinceStartup - pending.SentAt < PendingLeaseRequestSeconds && pending.Craft.is_crafting &&
            ReferenceEquals(pending.Craft.current_craft, pending.AutopsyRecipe) &&
            pending.AutopsyBody.Matches(CurrentAutopsyBody(pending.Target.Wgo.data));

        private void PreserveResumedAutopsyInventory(CraftEventTarget target)
        {
            var craft = target.Craft;
            if (!target.Wgo.is_autopsy_table || !craft.is_crafting || craft.current_craft == null ||
                !craft.current_craft.IsBodyPartExtractionCraft() || craft.current_craft.is_auto ||
                !AutopsyBodySnapshot.TryCapture(CurrentAutopsyBody(target.Wgo.data), out _)) return;
            var owner = new AutopsyInventoryOwner { Target = target, Recipe = craft.current_craft };
            owner.HasRevision = stationLeaseRevisions.TryGetValue(target.UniqueId, out owner.Revision);
            if (!target.Context.Host)
            {
                if (!clientStationLeases.TryGetValue(target.UniqueId, out owner.Lease)) return;
                owner.Revision = owner.Lease.Revision;
            }
            if (AutopsyInventoryOwnerCurrent(owner) && (autopsyInventoryOwners.Count < 128 || autopsyInventoryOwners.ContainsKey(target.UniqueId)))
                autopsyInventoryOwners[target.UniqueId] = owner;
        }

        // True means handled (including fail-closed). Only online extraction is
        // replaced; native insertion and offline/global crafting are unchanged.
        internal bool TryHandleAutopsyPress(AutopsyGUI gui, BaseItemCellGUI cell)
        {
            if (!IsOnline || GlobalCraftControlGUI.is_global_control_active ||
                cell?.item?.id == "insertion_button_pseudoitem") return false;
            if (activeAutopsy != null)
            {
                // The press is handled (the native extraction must not run beside the
                // online one), and the player is told why nothing happened.
                AutopsyFeedback("An autopsy is already being set up. Wait for it, or reopen the table and try again.");
                return true;
            }
            try
            {
                var station = AutopsyStation?.GetValue(gui) as WorldGameObject;
                var shownBody = AutopsyBody?.GetValue(gui) as Item;
                var component = station?.components?.craft;
                if (!IsSyncEnabled || gui == null || !gui.is_shown || station == null ||
                    !station.is_autopsy_table || AutopsyRecipe == null || AutopsyRemove == null || AutopsyCurrentItem == null ||
                    !TryCaptureCraftEventTarget(component, out var target) ||
                    !TryFindAutopsyPart(shownBody, cell?.item, out int group, out int child) ||
                    !AutopsyBodySnapshot.TryCapture(shownBody, out var snapshot))
                {
                    AutopsyFeedback("The autopsy selection is no longer available. Reopen the table and try again.");
                    return true;
                }
                Item body = CurrentAutopsyBody(station.data);
                if (!snapshot.Matches(body, out string mismatch) || !target.IsCurrent())
                {
                    ReportAutopsyMismatch("selection", mismatch);
                    AutopsyFeedback("The body changed while the menu was open. Reopen the table and select the part again.");
                    return true;
                }
                var recipe = AutopsyRecipe.Invoke(gui, new object[] { cell.item }) as CraftDefinition;
                if (recipe == null) return true; // Native unknown/unlocked-part behavior.
                if (!target.IsCurrent() || !recipe.IsBodyPartExtractionCraft() || recipe.is_auto ||
                    component.is_crafting || !component.IsCraftQueueEmpty())
                {
                    AutopsyFeedback("The autopsy table already has a job. Finish or cancel that job first.");
                    return true;
                }
                var intent = new AutopsyIntent
                {
                    Gui = gui, Target = target, Body = body, Snapshot = snapshot,
                    Recipe = recipe, RecipeId = recipe.id, PartId = cell.item.id,
                    Group = group, Child = child
                };
                activeAutopsy = intent;
                string question = GJL.L("extract_question", cell.item.definition.GetItemName(true));
                if (!AutopsyCurrent(intent)) { CancelAutopsy(intent, null); return true; }
                GUIElements.me.dialog.OpenYesNo(question,
                    () => ConfirmAutopsy(intent), () => CancelAutopsy(intent, null), null);
            }
            catch (Exception ex)
            {
                CancelAutopsy(activeAutopsy, "Could not prepare the autopsy. No part was removed; reopen the table and retry.");
                CoopMod.Logger.LogWarning("[Autopsy] Preparation failed: " + ex.GetType().Name);
            }
            return true;
        }

        private bool AutopsyCurrent(AutopsyIntent intent)
        {
            return intent != null && ReferenceEquals(activeAutopsy, intent) && intent.Gui != null &&
                !GlobalCraftControlGUI.is_global_control_active &&
                intent.Gui.is_shown && ReferenceEquals(AutopsyStation.GetValue(intent.Gui), intent.Target.Wgo) &&
                intent.Target.IsCurrent() && intent.Recipe != null && intent.Recipe.id == intent.RecipeId &&
                intent.Recipe.IsBodyPartExtractionCraft() && !intent.Recipe.is_auto &&
                ReferenceEquals(CurrentAutopsyBody(intent.Target.Wgo.data), intent.Body);
        }

        private void ConfirmAutopsy(AutopsyIntent intent)
        {
            if (!AutopsyCurrent(intent) || intent.Waiting || intent.Executing) return;
            if (!intent.Snapshot.Matches(intent.Body, out string mismatch))
            {
                ReportAutopsyMismatch("confirmation", mismatch);
                CancelAutopsy(intent, "The body changed. Reopen the table and try again.");
                return;
            }
            intent.Waiting = true;
            intent.RequestedAt = Time.realtimeSinceStartup;
            var disposition = PrepareStationLease(intent.Target.Craft, intent.Recipe);
            if (!AutopsyCurrent(intent)) { CancelAutopsy(intent, null); return; }
            if (disposition == StationLeaseDisposition.Granted) { ExecuteAutopsy(intent); return; }
            if (disposition != StationLeaseDisposition.RequestRequired)
            {
                CancelAutopsy(intent, "The autopsy table is busy. No part was removed; try again shortly.");
                return;
            }
            RequestStationLease(intent.Target.Craft, intent.Recipe, () => ExecuteAutopsy(intent));
            if (pendingLeaseRequests.TryGetValue(intent.Target.UniqueId, out var pending))
            {
                intent.Pending = pending;
                intent.Target = pending.Target;
                pending.Failed = () => CancelAutopsy(intent, "The autopsy request was not accepted. No part was removed; try again shortly.");
            }
            else CancelAutopsy(intent, "Could not request the autopsy table. No part was removed; try again shortly.");
        }

        private void ExecuteAutopsy(AutopsyIntent intent)
        {
            try { ExecuteAutopsyCore(intent); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[Autopsy] Execution failed: " + ex.GetType().Name);
                CancelAutopsy(intent, "The autopsy could not finish starting. Reopen the table to check the job.");
            }
        }

        private void ExecuteAutopsyCore(AutopsyIntent intent)
        {
            if (!AutopsyCurrent(intent) || intent.Executing ||
                Time.realtimeSinceStartup - intent.RequestedAt >= PendingLeaseRequestSeconds ||
                !intent.Snapshot.Matches(intent.Body))
            {
                if (intent?.Snapshot != null && !intent.Snapshot.Matches(intent.Body, out string mismatch))
                    ReportAutopsyMismatch("lease execution", mismatch);
                CancelAutopsy(intent, "The autopsy request expired or the body changed. No part was removed; try again.");
                return;
            }
            var craft = intent.Target.Craft;
            var part = GetAutopsyPart(intent.Body, intent.Group, intent.Child, out var parent);
            var recipe = part == null ? null : AutopsyRecipe.Invoke(intent.Gui, new object[] { part }) as CraftDefinition;
            Func<bool> ready = () => AutopsyCurrent(intent) && !craft.is_crafting && craft.IsCraftQueueEmpty() &&
                intent.Snapshot.Matches(intent.Body) && ReferenceEquals(GetAutopsyPart(intent.Body, intent.Group, intent.Child, out var liveParent), part) &&
                ReferenceEquals(parent, liveParent) && part != null && part.id == intent.PartId && part.value == 1;
            if (part == null || !ReferenceEquals(recipe, intent.Recipe) ||
                craft.is_crafting || !craft.IsCraftQueueEmpty() ||
                !intent.Target.Context.Authorize(ready, outgoing: true) || !ready() ||
                !ReferenceEquals(AutopsyRecipe.Invoke(intent.Gui, new object[] { part }), intent.Recipe) || !ready())
            {
                CancelAutopsy(intent, "The autopsy selection changed. No part was removed; reopen the table.");
                return;
            }
            int index = parent.IndexOf(part);
            int originalValue = part.value;
            byte[] partDigest = AutopsyPartDigest(intent.RecipeId, part.id, originalValue, index,
                AutopsyBodyLayout(intent.Body));
            Item[] before = parent.ToArray();
            var originalRecipe = craft.current_craft;
            var originalCurrentItem = AutopsyCurrentItem.GetValue(craft);
            if (!AutopsyReceiptWritten(autopsyRunningReceipt, intent, partDigest))
            {
                CoopMod.Logger.LogWarning("[Autopsy] The part move of '" + intent.PartId + "' was not recorded: " +
                    (autopsyRunningReceipt == null ? "no record writer is bound"
                        : string.IsNullOrEmpty(Persistence.CampaignProtectiveRecords.LastCraftRunningRefusal)
                            ? "the record writer refused" : Persistence.CampaignProtectiveRecords.LastCraftRunningRefusal));
                CancelAutopsy(intent, "The autopsy could not be recorded. No part was removed; try again.");
                return;
            }
            intent.Executing = true;
            if (!TryPrepareAutopsyInventoryOwner(intent, out var inventoryOwner))
            {
                intent.Executing = false;
                CancelAutopsy(intent, "The autopsy ownership changed. No part was removed; try again.");
                return;
            }
            bool started = false, removed = false, returnedSuccessfully = false;
            autopsyMutationDepth++;
            try
            {
                // Preserve native order, but only after host approval. Mutation
                // capture is held until start succeeds or exact rollback finishes.
                AutopsyRemove.Invoke(null, new object[] { intent.Body, part });
                removed = parent.Count == before.Length - 1 && !parent.Contains(part);
                if (removed && AutopsyCurrent(intent))
                    returnedSuccessfully = craft.CraftAsPlayer(intent.Recipe, part, null, null, false, 1, null);
            }
            catch (Exception ex) { CoopMod.Logger.LogWarning("[Autopsy] Start failed: " + ex.GetType().Name); }
            finally
            {
                try
                {
                    // CraftReally commits these fields BEFORE its sound/animation/
                    // state callbacks. A later exception must not resurrect an
                    // already consumed part (stackable flesh has no _current_item).
                    started = removed && craft.is_crafting && ReferenceEquals(craft.current_craft, intent.Recipe);
                    // Never restore into another body/world, changed native job,
                    // or hidden native custody, even when CraftAsPlayer returned
                    // false/threw. Roll back only an exact failed-before-start.
                    // The game resets its item field at the top of every start and
                    // never clears it when a craft ends, so a table that extracted
                    // before holds a stale item there: a field the failed call left
                    // empty is no new custody, only one holding something else is.
                    object currentItem = AutopsyCurrentItem.GetValue(craft);
                    if (!started && removed && AutopsyCurrent(intent) && !craft.is_crafting &&
                        craft.IsCraftQueueEmpty() && ReferenceEquals(craft.current_craft, originalRecipe) &&
                        (currentItem == null || ReferenceEquals(currentItem, originalCurrentItem)) &&
                        !ReferenceEquals(originalCurrentItem, part) && parent.Count == before.Length - 1)
                    {
                        bool unchanged = true;
                        for (int i = 0; i < parent.Count; i++)
                            if (!ReferenceEquals(parent[i], before[i < index ? i : i + 1])) unchanged = false;
                        if (unchanged) { part.value = originalValue; parent.Insert(index, part); }
                    }
                }
                finally
                {
                    autopsyMutationDepth--;
                    inventoryOwner.Starting = false;
                    if (!started && autopsyInventoryOwners.TryGetValue(intent.Target.UniqueId, out var currentOwner) &&
                        ReferenceEquals(currentOwner, inventoryOwner)) autopsyInventoryOwners.Remove(intent.Target.UniqueId);
                }
            }
            bool current = AutopsyCurrent(intent);
            // A thrown native callback bypasses CraftReally's Harmony postfix.
            // Recover only its bookkeeping for this exact committed job; never
            // replay CraftAsPlayer, outputs, callbacks, or body mutation.
            if (current && started && !returnedSuccessfully) NotifyLocalCraftStarted(craft);
            if (current) InventorySync.Instance?.NotifyInventoryMutated(intent.Target.Wgo, force: true);
            if (!started)
            {
                // Phase D d-save1b2: a start that failed here after Running. The rollback in the finally block above has put
                // the part back into its body (its exact failed-before-start path). Record Abandoned, so the move can run again
                // once that is published. A part that did not go back keeps Running, which reads as Unknown and is never re-run.
                if (parent.Contains(part) && !AutopsyReceiptWritten(autopsyAbandonedReceipt, intent, partDigest))
                    CoopMod.Logger.LogError("[Autopsy] The failed start could not be recorded as abandoned; the part stays Running.");
                CancelAutopsy(intent, "The autopsy could not start. Reopen the table and try again.");
                return;
            }
            if (!AutopsyReceiptWritten(autopsyAppliedReceipt, intent, partDigest))
                CoopMod.Logger.LogError("[Autopsy] The craft started but its completion could not be recorded; the part stays Running.");
            activeAutopsy = null;
            if (current) intent.Gui.Hide(true);
        }

        internal void CancelAutopsyForGui(AutopsyGUI gui)
        {
            if (activeAutopsy != null && ReferenceEquals(activeAutopsy.Gui, gui) && !activeAutopsy.Executing)
                CancelAutopsy(activeAutopsy, null);
        }

        internal void CancelAutopsyForStation(WorldGameObject station)
        {
            if (activeAutopsy != null && ReferenceEquals(activeAutopsy.Target.Wgo, station) && !activeAutopsy.Executing)
                CancelAutopsy(activeAutopsy, null);
        }

        private void TickAutopsy()
        {
            var intent = activeAutopsy;
            if (intent == null || intent.Executing) return;
            if (!AutopsyCurrent(intent)) { CancelAutopsy(intent, null); return; }
            if (intent.Waiting && Time.realtimeSinceStartup - intent.RequestedAt >= PendingLeaseRequestSeconds)
                CancelAutopsy(intent, "The autopsy request timed out. No part was removed; try again.");
        }

        private void CancelAutopsy(AutopsyIntent intent, string message)
        {
            if (intent == null || !ReferenceEquals(activeAutopsy, intent)) return;
            activeAutopsy = null;
            if (intent.Pending != null && pendingLeaseRequests.TryGetValue(intent.Target.UniqueId, out var pending) &&
                ReferenceEquals(pending, intent.Pending)) pendingLeaseRequests.Remove(intent.Target.UniqueId);
            if (intent.Waiting && intent.Target.IsCurrent()) ReleaseUnusedStationLease(intent.Target.Craft);
            if (message != null && intent.Target.Context.IsCurrent()) AutopsyFeedback(message);
        }

        private void AutopsyFeedback(string message)
        {
            if (Time.realtimeSinceStartup < nextAutopsyFeedbackAt) return;
            nextAutopsyFeedbackAt = Time.realtimeSinceStartup + 2f;
            ShowStationRefusal(message, "Can't extract");
        }

        private void ReportAutopsyMismatch(string stage, string field)
        {
            if (string.IsNullOrEmpty(field) || Time.realtimeSinceStartup < nextAutopsyDiagnosticAt) return;
            nextAutopsyDiagnosticAt = Time.realtimeSinceStartup + 2f;
            CoopMod.Logger.LogWarning("[Autopsy] " + stage + " corpse mismatch at " + field + "; no part removed.");
        }

        internal AutopsyInventoryRefresh PrepareAutopsyInventoryRefresh(WorldGameObject station, Item replacement)
        {
            var intent = activeAutopsy;
            if (intent == null || !ReferenceEquals(intent.Target.Wgo, station))
            {
                if (station == null || !pendingLeaseRequests.TryGetValue(station.unique_id, out var pending) ||
                    !ReferenceEquals(pending.Target?.Wgo, station) || pending.AutopsyBody == null) return null;
                if (!InventorySync.IsApplyingRemote || !PendingAutopsyWorkCurrent(pending) ||
                    !pending.AutopsyBody.Matches(CurrentAutopsyBody(replacement)))
                {
                    pendingLeaseRequests.Remove(station.unique_id);
                    return null;
                }
                return new AutopsyInventoryRefresh { PendingWork = pending, Before = station.data, After = replacement };
            }
            Item body = CurrentAutopsyBody(replacement);
            if (!InventorySync.IsApplyingRemote || intent.Executing || !AutopsyCurrent(intent) ||
                !intent.Snapshot.Matches(intent.Body) || !intent.Snapshot.Matches(body))
            {
                if (!intent.Snapshot.Matches(intent.Body, out string mismatch) ||
                    !intent.Snapshot.Matches(body, out mismatch)) ReportAutopsyMismatch("inventory refresh", mismatch);
                CancelAutopsy(intent, "The body changed. No part was removed; reopen the autopsy table.");
                return null;
            }
            return new AutopsyInventoryRefresh { Intent = intent, Before = station.data, After = replacement, Body = body };
        }

        internal void CompleteAutopsyInventoryRefresh(AutopsyInventoryRefresh refresh)
        {
            if (refresh?.PendingWork is PendingLeaseRequest pending)
            {
                if (!pendingLeaseRequests.TryGetValue(pending.Target.UniqueId, out var current) || !ReferenceEquals(current, pending)) return;
                if (!InventorySync.IsApplyingRemote || !pending.Target.TryAdoptAutopsyInventoryRefresh(refresh.Before, refresh.After) ||
                    !PendingAutopsyWorkCurrent(pending)) pendingLeaseRequests.Remove(pending.Target.UniqueId);
                else QueueAutopsyChoicesView(pending.Target.Wgo);
                return;
            }
            if (refresh == null || !(refresh.Intent is AutopsyIntent intent) || !ReferenceEquals(activeAutopsy, intent)) return;
            if (!InventorySync.IsApplyingRemote || !intent.Target.TryAdoptAutopsyInventoryRefresh(refresh.Before, refresh.After))
            { CancelAutopsy(intent, null); return; }
            intent.Body = refresh.Body;
            QueueAutopsyChoicesView(intent.Target.Wgo);
        }

        // Whether this craft is the extraction of one body part at an autopsy table.
        // Its completion drops the extracted part, so the producer ledger attributes
        // it as an autopsy output rather than as an ordinary craft output.
        internal static bool IsAutopsyExtractionCraft(CraftComponent craft, CraftDefinition recipe) =>
            craft?.wgo != null && craft.wgo.is_autopsy_table && recipe != null &&
            recipe.IsBodyPartExtractionCraft() && !recipe.is_auto;

        // The items an extraction took: the extracted part the craft holds as its
        // current item, then whatever else the craft's own list of used items holds.
        internal static NativeProducerStack[] ReadAutopsyConsumedItems(CraftComponent craft)
        {
            var stacks = new List<NativeProducerStack>();
            Item part = AutopsyCurrentItem?.GetValue(craft) as Item;
            if (part != null && !string.IsNullOrEmpty(part.id))
                stacks.Add(new NativeProducerStack(part.id, part.value));
            NativeProducerStack[] used = ReadConsumedItems(craft);
            if (used != null)
                for (int i = 0; i < used.Length &&
                        stacks.Count < NativeProducerAttribution.MaxConsumedStacks; i++)
                    stacks.Add(used[i]);
            return stacks.Count == 0 ? null : stacks.ToArray();
        }

        private static Item CurrentAutopsyBody(Item data) => data?.inventory?.Count == 1 &&
            data.inventory[0]?.id == "body" && data.inventory[0].value == 1 ? data.inventory[0] : null;

        private static bool TryFindAutopsyPart(Item body, Item selected, out int group, out int child)
        {
            group = child = -1;
            if (body?.inventory == null || selected == null || body.inventory.Count > 128) return false;
            int matches = 0;
            for (int i = 0; i < body.inventory.Count; i++)
            {
                Item item = body.inventory[i];
                if (item == null || item.inventory == null || item.inventory.Count > 128) return false;
                if (item.id == selected.id) matches++;
                if (ReferenceEquals(item, selected)) { group = i; child = -1; }
                for (int j = 0; j < item.inventory.Count; j++)
                {
                    if (item.inventory[j]?.id == selected.id) matches++;
                    if (ReferenceEquals(item.inventory[j], selected)) { group = i; child = j; }
                }
            }
            return group >= 0 && matches == 1;
        }

        private static Item GetAutopsyPart(Item body, int group, int child, out List<Item> parent)
        {
            parent = body?.inventory;
            if (parent == null || group < 0 || group >= parent.Count) return null;
            if (child < 0) return parent[group];
            parent = parent[group]?.inventory;
            return parent != null && child < parent.Count ? parent[child] : null;
        }
    }
}
