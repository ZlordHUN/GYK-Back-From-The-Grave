using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Phase B (P2B-S3, decision B5): in an online session a cancel of a running batch ends the whole job.
    //
    // The game's own Cancel drops the craft's whole list of used items at the station, finished units included, and then
    // calls End, which only counts one unit down while the amount is above one. The rest of the batch kept running with
    // no materials behind it: one free unit per remaining amount, and a custody record of the batch that a later restore
    // order could pay out a second time. The cancel gate (CraftCancelGatePatch) therefore asks here, for the one
    // invocation whose native cancel is about to run, to set the amount to one before the game's code runs. End then ends
    // the job, the used list is dropped once, and no unit follows.
    //
    // Nothing is sent: the canceller ends its job natively and the craft state it publishes carries the end, as for any
    // cancel of one unit. The rule applies only under the station-gate conditions (an enabled, online lane and work the
    // lane arbitrates) and never while this game applies another game's state, completion or a remote-apply window.
    // Offline play and work the lane does not arbitrate keep the game's rule.
    //
    // What the finalizer settles afterwards, without ever throwing:
    //  - The game's cancel did not reach its refund (it threw first, or another patch skipped it) and this game's list
    //    of used items still holds the materials: the amount is put back, so the batch keeps its materials and its
    //    other units. Nothing is lost.
    //  - This game's own refund ran (a non-empty list was replaced): the start record of this very start is marked
    //    refunded, so no later regular order for it pays the same materials again (a restore order is not answered by
    //    the mark, see ExecuteSettleOrder), and on the host the Held
    //    record that names the host as payer of this very start is retired. A record naming another payer is left to
    //    the settlement and tick rules.
    //  - The list was empty when the cancel began (another player's craft whose payer already took its materials back,
    //    or a station-held record the host already refunded): nothing of this game's is owed, so the amount stays at
    //    one. A cancel that then throws leaves at most one unit running.
    //  - Whenever the amount stays at one, the station inventory the units that never ran took at the start
    //    (needs_from_wgo times the units less the one in progress) is put back straight into the station's own
    //    inventory, the inverse of the start's removal; only what does not fit goes to storage or the ground.
    public partial class CraftSync
    {
        /// <summary>
        /// What one whole-batch cancel carries from the cancel gate's prefix to its finalizer: the exact station, craft,
        /// recipe and amount it changed, the very list of used items and start record it began with, and the host's own
        /// custody record of that start.
        /// </summary>
        internal sealed class WholeBatchCancel
        {
            internal CraftSync Receiver;
            internal CraftEventTarget Target;
            internal CraftComponent Craft;
            internal CraftDefinition Recipe;
            internal long UniqueId;
            internal int Amount;
            internal List<Item> Used;
            internal bool HadMaterials;
            internal StartedJob Started;
            internal Guid HostRecord;
            internal bool OriginalSkipped;
            internal bool Closed;
        }

        /// <summary>
        /// Called by the cancel gate for the invocation whose native cancel runs, after its attribution opened. Returns the
        /// token of a whole-batch cancel when this game is online, the station is arbitrated and a batch (an amount above
        /// one) is running, and sets the amount to one. Returns null, changing nothing, in every other case, and never
        /// throws.
        /// </summary>
        internal static WholeBatchCancel BeginWholeBatchCancel(CraftComponent craft)
        {
            try
            {
                CraftSync receiver = Instance;
                if (receiver == null || craft?.wgo == null || receiver.isApplyingRemoteCraftCompletion ||
                    receiver.isApplyingRemoteCraftState || GlobalRemoteApplyActive)
                    return null;
                CraftDefinition recipe = craft.current_craft;
                int amount = craft.craft_amount;
                if (recipe == null || string.IsNullOrEmpty(recipe.id) || !craft.is_crafting || amount <= 1 ||
                    !receiver.ShouldArbitrateStation(craft, recipe) || StartUsedItemsField == null)
                    return null;
                if (!receiver.TryCaptureCraftEventTarget(craft, out CraftEventTarget target) || !target.IsCurrent())
                    return null;
                var used = StartUsedItemsField.GetValue(craft) as List<Item>;
                if (used == null) return null;

                long uniqueId = craft.wgo.unique_id;
                var token = new WholeBatchCancel
                {
                    Receiver = receiver, Target = target, Craft = craft, Recipe = recipe, UniqueId = uniqueId,
                    Amount = amount, Used = used, HadMaterials = used.Count > 0
                };
                if (token.HadMaterials)
                {
                    // Only this game's own record of exactly this start may be marked later.
                    if (receiver.startedHere.TryGetValue(uniqueId, out StartedJob started) && started != null &&
                        ReferenceEquals(started.Used, used) && started.RecipeId == recipe.id)
                        token.Started = started;
                    if (receiver.IsHost) token.HostRecord = receiver.HostRecordOfLocalPayer(uniqueId, recipe.id);
                }

                // The one write, last: nothing above can leave the amount changed, and nothing changes it if the station
                // moved on while the proofs were read.
                if (!target.IsCurrent() || craft.craft_amount != amount || !ReferenceEquals(craft.current_craft, recipe))
                    return null;
                craft.craft_amount = 1;
                CoopMod.Logger.LogInfo(
                    $"{receiver.LogPrefix} A cancel of a batch of {amount} {recipe.id} on {craft.wgo.obj_id} (uid={uniqueId}) ends the whole job.");
                return token;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The game's native cancel never ran (another patch skipped it): the finalizer puts the amount back.</summary>
        internal static void NoteWholeBatchCancelSkipped(WholeBatchCancel token)
        {
            if (token != null) token.OriginalSkipped = true;
        }

        /// <summary>
        /// The cancel gate's finalizer: settles the whole-batch cancel against what the native cancel really did. The game's
        /// exception, if any, is only noted here; the gate returns it unchanged. Never throws.
        /// </summary>
        internal static void CompleteWholeBatchCancel(WholeBatchCancel token, Exception error)
        {
            if (token == null || token.Closed) return;
            token.Closed = true;
            try
            {
                token.Receiver?.FinishWholeBatchCancel(token, error);
            }
            catch (Exception)
            {
                // The game's exception, not ours, must reach the caller.
            }
        }

        private void FinishWholeBatchCancel(WholeBatchCancel token, Exception error)
        {
            CraftComponent craft = token.Craft;
            var current = StartUsedItemsField?.GetValue(craft) as List<Item>;
            // The native cancel replaces the list with a new one when it drops it; the list this cancel began with is
            // still the field's value only if no refund happened.
            bool refunded = token.HadMaterials && !ReferenceEquals(current, token.Used);
            if (token.OriginalSkipped || (token.HadMaterials && !refunded))
            {
                RestoreBatchAmount(token, craft, current, error);
                return;
            }
            // The units that never ran took their share of the station's own inventory at the start (the fire of an oven or a
            // furnace); the game's cancel returns none of it, so it is put back here, whatever the used list did.
            ReturnStationInputsOfCancelledUnits(token);
            if (!refunded) return;

            // This game's own refund ran. Mark the start record of this very start, and on the host retire its own record.
            if (!ReferenceEquals(Instance, this) || token.Target?.Context == null || !token.Target.Context.IsCurrent()) return;
            if (token.Started != null && startedHere.TryGetValue(token.UniqueId, out StartedJob entry) &&
                ReferenceEquals(entry, token.Started))
                entry.RefundedByOwnCancel = true;
            if (error != null)
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} A cancel of {token.Recipe.id} on {craft.wgo?.obj_id} dropped its materials and then failed " +
                    $"({error.GetType().Name}); the start is marked refunded so nobody pays it again.");
            RetireHostRecordOfOwnCancel(token);
        }

        // A start takes needs_from_wgo (the recipe's station inventory, per unit) from the station for every unit of the batch at
        // once (CraftComponent.cs:1094), and the game's cancel returns only the used list. With the batch ended by this cancel,
        // the units that never ran (the amount less the one the game's own cancel ends) would lose that share for good, so it goes
        // back. It goes straight into the station's own data, the inverse of the start's removal: the game's TryPutToInventory
        // would put nothing into the station (an object that is not a player takes only the items its definition lists in
        // can_insert_items, and no station that needs fire lists fire), and fire in a chest or on the ground cannot fuel anything.
        // Only what the station's own inventory cannot hold goes to the zone's storage and then to the ground at the station. The
        // unit in progress keeps the game's rule. Written only for the session and the station the cancel began under, and
        // published the way a cancel's own end publishes the station's inventory. Never throws.
        private void ReturnStationInputsOfCancelledUnits(WholeBatchCancel token)
        {
            try
            {
                CraftDefinition recipe = token.Recipe;
                int units = token.Amount - 1;
                if (units <= 0 || recipe?.needs_from_wgo == null || recipe.needs_from_wgo.Count == 0) return;
                WorldGameObject station = token.Target?.Wgo;
                Func<bool> current = () => ReferenceEquals(Instance, this) && token.Target != null && token.Target.IsCurrent();
                if (station == null || !current()) return;
                Item data = station.data;
                if (data == null) return;

                var items = new List<Item>(recipe.needs_from_wgo.Count);
                foreach (Item need in recipe.needs_from_wgo)
                {
                    if (need == null || string.IsNullOrEmpty(need.id) || need.value <= 0) continue;
                    long total = (long)need.value * units;
                    if (total > int.MaxValue) return;
                    items.Add(new Item(need.id, (int)total));
                }
                if (items.Count == 0 || !current()) return;

                var leftovers = new List<Item>();
                int intoStation = 0;
                foreach (Item item in items)
                {
                    int room = data.CanAddCount(item.id, true, true);
                    if (!current()) return;
                    int put = Math.Min(item.value, Math.Max(0, room));
                    if (put > 0)
                    {
                        if (!current()) return;
                        bool added = data.AddItem(new Item(item.id, put), true);
                        if (!current()) return;
                        if (added) intoStation += put;
                        else put = 0;
                    }
                    if (item.value - put > 0) leftovers.Add(new Item(item.id, item.value - put));
                }
                int overflow = 0;
                if (leftovers.Count > 0)
                {
                    overflow = TotalValue(leftovers);
                    if (!current()) return;
                    station.PutToAllPossibleInventories(leftovers, out List<Item> cannotPut);
                    if (!current()) return;
                    if (cannotPut != null && cannotPut.Count > 0)
                    {
                        if (!current()) return;
                        station.DropItems(cannotPut, Direction.None);
                        if (!current()) return;
                    }
                }
                if (intoStation > 0)
                {
                    try { InventorySync.Instance?.NotifyInventoryMutated(station, force: true); }
                    catch (Exception) { }
                }
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} A cancel of {units} unit(s) of {recipe.id} on {station.obj_id} put their station inputs back " +
                    $"({intoStation} into the station, {overflow} elsewhere).");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Putting the station inputs of a cancelled batch back failed: {ex.GetType().Name}");
            }
        }

        // The cancel did not reach its refund: put the amount back, but only while the station still shows exactly the job this
        // cancel began with and the amount this cancel wrote.
        private void RestoreBatchAmount(WholeBatchCancel token, CraftComponent craft, List<Item> current, Exception error)
        {
            if (token == null || !ReferenceEquals(token.Receiver, this) ||
                !ReferenceEquals(Instance, this) || token.Target == null || !token.Target.IsCurrent() ||
                craft == null || !ReferenceEquals(token.Craft, craft) || craft.wgo == null ||
                !ReferenceEquals(craft.wgo, token.Target.Wgo) || !craft.is_crafting ||
                !ReferenceEquals(craft.current_craft, token.Recipe) || craft.craft_amount != 1 ||
                !ReferenceEquals(current, token.Used) || !token.Target.IsCurrent())
                return;
            craft.craft_amount = token.Amount;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} A cancel of {token.Recipe.id} on {craft.wgo.obj_id} did not reach its refund" +
                (error == null ? string.Empty : $" ({error.GetType().Name})") + "; the batch keeps its amount and its materials.");
        }

        // The id of the Held record that names this host's own player as the payer of the job running at the station, or empty.
        private Guid HostRecordOfLocalPayer(long uniqueId, string recipeId)
        {
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            ulong local = LocalSteamId;
            if (custody == null || local == 0UL || !custody.TryGetByStation(uniqueId, out CraftPayerCustodyRecord record) ||
                record == null || record.IsStationHeld || record.State != CraftPayerCustodyState.Held ||
                record.Payer != local || record.Recipe != recipeId)
                return Guid.Empty;
            return record.CustodyId;
        }

        // The host's own player dropped its batch itself, so the record of that batch has served. Only the record captured when
        // the cancel began, and only while it is still that Held record of this host's player for this station and recipe: a
        // queued next craft that started meanwhile has a record of its own, which is never touched here.
        private void RetireHostRecordOfOwnCancel(WholeBatchCancel token)
        {
            if (token.HostRecord == Guid.Empty || !IsHost) return;
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            ulong local = LocalSteamId;
            if (custody == null || local == 0UL || !custody.TryGet(token.HostRecord, out CraftPayerCustodyRecord record) ||
                record == null || record.IsStationHeld || record.State != CraftPayerCustodyState.Held || record.Payer != local ||
                record.StationUniqueId != token.UniqueId || record.Recipe != token.Recipe.id)
                return;
            if (custody.TryRetire(token.HostRecord))
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} The host's own cancel of {token.Recipe.id} (uid={token.UniqueId}) dropped the batch; its record is retired.");
        }
    }
}
