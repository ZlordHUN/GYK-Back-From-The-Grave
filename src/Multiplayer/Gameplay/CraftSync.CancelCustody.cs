using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The cancel stage of a craft, seen from the game whose player pressed it. The game's Cancel drops the
    // craft's list of used items at the station and then ends the craft. That list is a record only the game
    // that ran the start (CraftReally) has: the station state on the wire carries no list of used items, so
    // the host and every other client rebuild a running craft with an empty list, and their Cancel ends the
    // craft and returns nothing. The materials the paying player spent would be lost.
    //
    // Until the list travels with the state, a cancel of a craft that took materials is allowed only on the
    // game that holds the record. Everything else about a cancel (the station lease, the queued entries, the
    // dialog, the hand-back) is unchanged, and so is finishing the craft: any player may still work it to the
    // end. No wire byte, opcode, save byte or protocol revision is involved.
    //
    // Phase A (A13e) lifts the refusal for a present payer: the game that holds no record asks the host to have
    // the payer's game take its materials back first (CraftSync.Settlement.cs), and it cancels under the lease
    // that settlement granted. A payer who is away, whose record was replaced or whose craft has no personal
    // payer (a host worker's or an automatic recipe) is still refused, now with a line that says why.
    //
    // Removing the station in build mode is not a cancel but returns materials the same way: the game drops the
    // recipe's basic materials at the station for anyone to take, or destroys the station and loses them. It is
    // never settled. Another player's removal of a station that runs a paid craft is refused, and the host decides it:
    // a guest cannot tell a host worker's or an automatic station's craft from another player's, so it refuses on its own
    // only where it cannot read its record (MayStartStationRemoval) and otherwise sends the request. The host runs every
    // shared removal and judges it by the payer it has on record (MayHostRunStationRemoval, which also judges the host's
    // own press), and answers a refused guest request with a refusal frame whose code says why. Only the payer, or the
    // craft finishing, frees the station. The host's records are the job record of the process (the payer, or the memory
    // that the host's own worker or an automatic recipe started the job) and the custody record of the station, which a
    // restart keeps. A job none of them names is refused to a guest until the craft finishes (an interim limit, see the
    // craft boundary document); nothing is lost. Cancelling a pending removal is never refused.
    public partial class CraftSync
    {
        private const string ForeignCancelLine = "Only the player who started this craft can cancel it.";
        private const string ForeignCancelBubble = "Can't cancel";
        // The line of a refused removal, also shown by the game of a guest the host refused for another player's paid craft.
        internal const string ForeignRemovalLine =
            "Only the player who started this craft can remove the station while it works.";
        private const string ForeignRemovalBubble = "Can't remove";

        // The field the cancel rule reads. It has a handle of its own (the start custody keeps one too), and tests
        // replace it to model a game build without the field and a read that throws.
        internal static FieldInfo CancelUsedItemsField =
            typeof(CraftComponent).GetField("_cur_craft_items_used", BindingFlags.Instance | BindingFlags.NonPublic);

        // Whether this session already logged that the record could not be read: one warning per session, not per press.
        private bool cancelCustodyFaultLogged;

        /// <summary>
        /// Whether pressing cancel on this game would end a running craft that took materials and return
        /// none of them: the recipe takes materials and this game's list of used items is empty, so the
        /// materials belong to another player's game (or to a game that has since lost its record).
        /// A craft that takes nothing a cancel could return and a body-part craft (the autopsy transaction
        /// owns its custody) are never held back. When this game cannot tell, because the field that holds
        /// the list is missing or reading it throws, the answer is yes for a craft that may take materials:
        /// never lose items, a refused cancel is only a craft that goes on. One warning is logged per session.
        /// Never throws.
        /// </summary>
        /// <remarks>
        /// The game resets the list at the top of every start and never clears it when a craft ends, so a
        /// non-empty list is not by itself proof that the running craft is this game's. It is, in practice,
        /// because applying another player's running craft here replaces the list with an empty one
        /// (the native deserializer takes the adapter's empty list), and only a state equal to this game's
        /// own keeps it. Recipe and amount do not identify an operation; see the known limits in the
        /// craft boundary document.
        /// </remarks>
        internal bool CancelWouldStrandMaterials(CraftComponent craft) => CancelWouldStrandMaterials(craft, out _);

        /// <summary>
        /// <see cref="CancelWouldStrandMaterials(CraftComponent)"/> that also says whether this game could read
        /// its record: <paramref name="judged"/> is false when the answer is the fail-closed one because the
        /// record could not be read, which no settlement can repair. Never throws.
        /// </summary>
        internal bool CancelWouldStrandMaterials(CraftComponent craft, out bool judged)
        {
            judged = true;
            try
            {
                CraftDefinition recipe = craft?.current_craft;
                if (craft == null || !craft.is_crafting || recipe == null) return false;
                if (!RecipeTakesMaterials(recipe)) return false;
                FieldInfo field = CancelUsedItemsField;
                if (field == null)
                {
                    judged = false;
                    return CancelCustodyCannotBeJudged("the list of used items is not a field of this game");
                }
                var used = field.GetValue(craft) as List<Item>;
                return used == null || used.Count == 0;
            }
            catch (Exception ex)
            {
                judged = false;
                return CancelCustodyCannotBeJudged(ex.GetType().Name);
            }
        }

        // The cancel rule could not read this game's record, so it refuses (a loss is not acceptable, a refused
        // cancel is only a craft that goes on) and says so once per session.
        private bool CancelCustodyCannotBeJudged(string reason)
        {
            if (cancelCustodyFaultLogged) return true;
            cancelCustodyFaultLogged = true;
            try
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} The cancel custody check cannot read the craft's list of used items ({reason}); " +
                    "cancels of crafts that take materials are refused until it can.");
            }
            catch (Exception)
            {
                // A logger that throws never turns a refusal into a cancel.
            }
            return true;
        }

        /// <summary>
        /// The re-check at the effect boundary of an action that runs its steps later than the press: the
        /// queue panel's delete removes the entry and returns gratitude points before it cancels, and the
        /// cancel dialog clears the queue before it cancels. If this game's record of the craft's materials
        /// was replaced while the request for the station was out, or while the dialog was open, those steps
        /// must not run without their cancel. Shows the refusal when it holds them back.
        /// </summary>
        internal bool MayRunCancelSteps(CraftComponent craft)
        {
            if (!CancelWouldStrandMaterials(craft) || HoldsSettlementLease(craft)) return true;
            if (TryCaptureCraftEventTarget(craft, out var target)) LogForeignCancelRefused(craft, target);
            return false;
        }

        // The refusal of a cancel the game could not make whole: the red bubble over the character beside
        // one chat line, at most once every two seconds per station, sharing the window of the other
        // station refusals so that one press never produces a burst.
        private void LogForeignCancelRefused(CraftComponent craft, CraftEventTarget target)
        {
            long uniqueId = craft.wgo.unique_id;
            float now = Time.realtimeSinceStartup;
            if (stationBusyMessageAt.TryGetValue(uniqueId, out float lastAt) && now - lastAt < StationFeedbackSeconds)
                return;
            stationBusyMessageAt[uniqueId] = now;
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Refused a craft cancel on {craft.wgo.obj_id} (uid={uniqueId}); " +
                "this game holds no readable record of the materials the running craft took");
            if (!target.IsCurrent()) return;
            ShowStationRefusal(ForeignCancelLine, ForeignCancelBubble);
        }

        /// <summary>
        /// The gate of a build-mode removal that starts, asked on the game whose player pressed remove, by
        /// <c>SpawnSync.DecideNativeMarkForRemoval</c> before anything is requested or changed. A removal of a
        /// station that runs a craft which took materials drops the recipe's basic materials at the station for
        /// anyone to take (<c>StartRemovalCraft</c>), or destroys the station at once and loses them (a
        /// <c>_place</c> object or a removal without hit-point work), whoever paid. The player who paid is owed
        /// those materials. The host's own player is refused where the host holds no record of them
        /// (<see cref="CancelWouldStrandMaterials(CraftComponent)"/>, the rule a cancel follows) and no host record names the
        /// host's player as payer; a settlement lease this game holds for exactly this job lets it through
        /// (<see cref="HoldsSettlementLease"/>), as for the cancel steps.
        /// </summary>
        /// <remarks>
        /// A guest does not decide a shared removal on its own. Its list of used items is empty for a craft the host or another
        /// player started, which looks the same for a host worker's craft (never refused) and for another player's paid craft
        /// (refused), so a guest that can read its record sends the request, and the host judges it by the payer it has on record
        /// (<see cref="MayHostRunStationRemoval(WorldGameObject, ulong, out string, out HostRemovalRefusal)"/>) and answers a
        /// refusal with a frame. A guest that cannot read its record refuses (one warning per session), like the cancel.
        /// A pending removal is never held back: pressing remove on a station that is already being removed only switches the
        /// removal off. An idle station, the payer's own station and a craft that takes no material (or a body part) are not
        /// held back either, and neither is a station this game does not arbitrate, a session that is not online, and the
        /// replay of another game's state. A refusal on this game changes nothing, drops nothing and asks nobody; it shows the
        /// red bubble and one line, at most once every two seconds per station in the window the other station refusals share.
        /// The host's own player is also judged by the payer the host has on record, because the list a restart restores from the
        /// save can belong to another player's craft, and another player's work replaces the list with an empty one although the
        /// host's player paid: the removal runs when the host's job record or its custody record names the host's player as the
        /// payer (never when it names nobody). Never throws.
        /// </remarks>
        internal bool MayStartStationRemoval(WorldGameObject wgo)
        {
            try
            {
                if (wgo == null || wgo.is_removing) return true;
                if (!IsSyncEnabled || !IsOnline || isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion ||
                    GlobalRemoteApplyActive) return true;
                CraftComponent craft = wgo.components?.craft;
                if (craft == null || !craft.is_crafting || !ShouldArbitrateStation(craft, craft.current_craft)) return true;
                if (HoldsSettlementLease(craft)) return true;
                bool wouldStrand = CancelWouldStrandMaterials(craft, out bool judged);
                if (!wouldStrand)
                {
                    // This game holds the record of the materials. The host also asks the payer it has on record: the list of
                    // used items that a restart restores from the save can belong to another player's craft.
                    if (!IsHost || MayHostRunStationRemoval(wgo, LocalSteamId, out _)) return true;
                }
                else if (judged && !IsHost && WGOStateSync.IsAdmittedWorldObject(wgo))
                {
                    // A member cannot distinguish a host worker's station-held receipt from a foreign payer's craft.
                    // Shared removal runs on the host as an authenticated intent, where exact custody can be checked.
                    return true;
                }
                else if (judged && IsHost && HostRecordNamesLocalPlayerAsPayer(wgo, craft))
                {
                    // Another player's work on the host's own craft replaced the host's list with an empty one. The removal drops
                    // what the recipe needs, not the list, so it changes no outcome for the payer.
                    return true;
                }
                LogForeignRemovalRefused(craft);
                return false;
            }
            catch (Exception ex)
            {
                // A station this game cannot judge is not removed: a refused removal is only a station that stays.
                CancelCustodyCannotBeJudged("station removal check: " + ex.GetType().Name);
                return false;
            }
        }

        // The refusal of a removal that would hand the payer's materials to anyone: the red bubble over the
        // character beside one chat line, in the same two-second window per station as the cancel's.
        private void LogForeignRemovalRefused(CraftComponent craft)
        {
            long uniqueId = craft.wgo.unique_id;
            float now = Time.realtimeSinceStartup;
            if (stationBusyMessageAt.TryGetValue(uniqueId, out float lastAt) && now - lastAt < StationFeedbackSeconds)
                return;
            stationBusyMessageAt[uniqueId] = now;
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Refused a station removal on {craft.wgo.obj_id} (uid={uniqueId}); " +
                "the materials the running craft took are another player's, or this game holds no readable record of them");
            if (!TryCaptureCraftEventTarget(craft, out var target) || !target.IsCurrent()) return;
            ShowStationRefusal(ForeignRemovalLine, ForeignRemovalBubble);
        }

        /// <summary>
        /// A guest's game shows the host's refusal of its removal request: the red bubble over the character and one line, at most
        /// once every two seconds per station. The reason is the line's: another player's paid craft, or a host that could not prove
        /// who paid. Nothing else changes.
        /// </summary>
        internal void ReportHostRemovalRefusal(WorldGameObject station, string message)
        {
            if (station == null || station.unique_id <= 0L || !IsSyncEnabled || !IsOnline || IsHost) return;
            CoopMod.Logger.LogInfo($"{LogPrefix} The host refused removal of {station.obj_id} (uid={station.unique_id}).");
            TryShowStationRefusal(station.unique_id,
                string.IsNullOrEmpty(message) ? "The host could not verify this craft's materials." : message,
                ForeignRemovalBubble);
        }

        /// <summary>Why the host refused to run a player's removal of a station that works a paid craft.</summary>
        internal enum HostRemovalRefusal : byte
        {
            None = 0,
            /// <summary>The host's records name another player as the payer of the running job.</summary>
            ForeignPaidCraft = 1,
            /// <summary>No host record names the sender or proves the job has no personal payer.</summary>
            OwnershipNotProven = 2
        }

        // The host's memory of the jobs its own start began with no personal payer: a linked worker's start and an automatic
        // recipe's, by the station and the recipe the job runs. The job record names a payer or nobody, and nobody is also what
        // it says after the process restarted, so this memory is what lets the host say "no payer, by the host's own start".
        // It is in memory only: a restart forgets it, and the station's custody receipt (when the set is bound) proves the job
        // after that. It is written when the start records no personal payer, cleared when a payer is recorded for the station
        // (RecordJobPayer) and when the session ends (ResetSettlementState), and read only for the recipe it names.
        private readonly Dictionary<long, string> hostStationJobs = new Dictionary<long, string>();

        private void NoteHostStationJob(long uniqueId, string recipeId)
        {
            if (uniqueId <= 0L || string.IsNullOrEmpty(recipeId)) return;
            if (!hostStationJobs.ContainsKey(uniqueId) && hostStationJobs.Count >= MaxJobPayers) PruneHostStationJobs();
            // Beyond the bound a new job is not remembered, which refuses a guest's removal of it: the safe way.
            if (!hostStationJobs.ContainsKey(uniqueId) && hostStationJobs.Count >= MaxJobPayers) return;
            hostStationJobs[uniqueId] = recipeId;
        }

        private void ForgetHostStationJob(long uniqueId) => hostStationJobs.Remove(uniqueId);

        // Drops the memory of jobs that no longer run at their station.
        private void PruneHostStationJobs()
        {
            List<long> gone = null;
            foreach (KeyValuePair<long, string> pair in hostStationJobs)
            {
                WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(pair.Key, false);
                if (!IsCraftingRecipe(wgo?.components?.craft, pair.Value)) (gone ?? (gone = new List<long>())).Add(pair.Key);
            }
            if (gone != null) for (int i = 0; i < gone.Count; i++) hostStationJobs.Remove(gone[i]);
        }

        /// <summary>
        /// The host's own check of a request to start a removal, asked by
        /// <c>SpawnSync.HandleRemovalRequest</c> and <c>SpawnSync.HandleTimedRemovalRequest</c> (a start only) after the
        /// request has passed the sender, session, target and revision checks and just before the host runs the game's
        /// removal, and by <see cref="MayStartStationRemoval"/> for the host's own press. The game's removal drops the
        /// running craft's recipe materials at the station for anyone to take, or destroys the station with them, so it
        /// is refused unless the host's records prove the payer is the sender, or prove that the job has no personal payer.
        /// A job whose materials a settlement already returned to the payer is not held back, as the cancel is not.
        /// </summary>
        /// <param name="refusal">Null when allowed; otherwise why, for the host's log (no item contents).</param>
        /// <remarks>
        /// The host's records, in order: the job record of this process (its payer, and a settlement that returned the payer's
        /// materials to the sender while the sender's lease is live); then the station's custody record, which proves a payer only
        /// while it is Held or RefundOwed and still describes the running job (this station, object, tag, position, recipe and
        /// batch) and proves a worker's or automatic job only as an exact station-held receipt; then the host's memory that its
        /// own worker or automatic start began the job. A guest's request for a job none of them names is refused. The host's own
        /// press with no payer on record is allowed (its game recorded what its own start took), unless a custody record of a
        /// player's craft of this recipe exists at the station: a guest's craft runs here, whether or not that record still describes it. A station that is not crafting, a
        /// craft that takes no material or only a body part, work the lane does not arbitrate, a pending removal (its press only
        /// switches the removal off) and a session that is not online or not the host's are never refused. A host that cannot
        /// read the station refuses: a refused removal is only a station that stays. Reads only; never throws.
        /// </remarks>
        internal bool MayHostRunStationRemoval(WorldGameObject station, ulong sender, out string refusal) =>
            MayHostRunStationRemoval(station, sender, out refusal, out _);

        /// <summary>
        /// <see cref="MayHostRunStationRemoval(WorldGameObject, ulong, out string)"/> that also says which kind of refusal it is:
        /// <paramref name="reason"/> is <see cref="HostRemovalRefusal.ForeignPaidCraft"/> when a host record names another player
        /// as the payer, and <see cref="HostRemovalRefusal.OwnershipNotProven"/> when no record proves anything or the station
        /// could not be read. The host sends it to the guest, which shows the line that fits.
        /// </summary>
        internal bool MayHostRunStationRemoval(WorldGameObject station, ulong sender, out string refusal,
            out HostRemovalRefusal reason)
        {
            refusal = null;
            reason = HostRemovalRefusal.None;
            try
            {
                if (station == null || !IsHost || !IsSyncEnabled || !IsOnline) return true;
                if (station.is_removed || station.is_removing) return true;
                CraftComponent craft = station.components?.craft;
                CraftDefinition recipe = craft?.current_craft;
                if (craft == null || !craft.is_crafting || recipe == null || !IsExclusiveStationWork(craft, recipe) ||
                    !RecipeTakesMaterials(recipe)) return true;

                ulong payer = ReadHostRecordedPayer(station, craft, recipe, sender, out bool settled, out bool hostJob,
                    out bool playerRecord);
                if (payer == sender || settled) return true;
                // The host's own press with no payer on record is allowed (its game recorded what its own start took), but not
                // while a player's record of the running recipe exists that no longer describes the job: a guest's craft runs here.
                if (payer == 0UL && ((sender == LocalSteamId && !playerRecord) || hostJob)) return true;
                if (payer == 0UL)
                {
                    reason = HostRemovalRefusal.OwnershipNotProven;
                    refusal = "no host record names who paid the running craft";
                }
                else
                {
                    reason = HostRemovalRefusal.ForeignPaidCraft;
                    refusal = "the running craft is another player's paid craft";
                }
                return false;
            }
            catch (Exception ex)
            {
                reason = HostRemovalRefusal.OwnershipNotProven;
                refusal = "the station could not be read (" + ex.GetType().Name + ")";
                return false;
            }
        }

        // Whether the host's own records name the host's player as the payer of the job this station runs (never when they name
        // nobody): the host's press is allowed on that word although its list of used items was replaced by another player's work.
        private bool HostRecordNamesLocalPlayerAsPayer(WorldGameObject station, CraftComponent craft)
        {
            CraftDefinition recipe = craft?.current_craft;
            if (!IsHost || LocalSteamId == 0UL || station == null || recipe == null || !IsExclusiveStationWork(craft, recipe) ||
                !RecipeTakesMaterials(recipe)) return false;
            return ReadHostRecordedPayer(station, craft, recipe, LocalSteamId, out _, out _, out _) == LocalSteamId;
        }

        // Reads the host's records of the job this station runs. Returns the payer they name (zero when they name nobody).
        // settled: a settlement returned the payer's materials to this sender and its lease is live. hostJob: the records prove
        // that the job has no personal payer (an exact station-held receipt, or the host's memory of its own start). playerRecord:
        // a custody record of a player's craft of this recipe exists at the station, whether or not it describes the job. Reads only.
        private ulong ReadHostRecordedPayer(WorldGameObject station, CraftComponent craft, CraftDefinition recipe, ulong sender,
            out bool settled, out bool hostJob, out bool playerRecord)
        {
            settled = false;
            hostJob = false;
            playerRecord = false;
            long uniqueId = station.unique_id;
            if (jobPayers.TryGetValue(uniqueId, out JobPayer job) && job != null && job.RecipeId == recipe.id)
            {
                if (settlements.TryGetValue(uniqueId, out Settlement settlement) &&
                    settlement.State == SettlementState.Settled && ReferenceEquals(settlement.Job, job) &&
                    settlement.Requester == sender)
                {
                    float now = Time.realtimeSinceStartup;
                    settled = sender == LocalSteamId
                        ? settlement.HostLeaseUntil > now
                        : remoteCraftAuthority.TryGetValue(uniqueId, out ulong leaseHolder) &&
                            leaseHolder == sender && remoteCraftAuthorityExpiresAt.TryGetValue(uniqueId, out float leaseUntil) &&
                            leaseUntil > now;
                }
                return job.Payer;
            }

            // After a restart the job record is gone with the process; custody can still prove the exact payer or the
            // station-held receipt for this running job.
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody != null && custody.TryGetByStation(uniqueId, out CraftPayerCustodyRecord record) &&
                record != null && record.Recipe == recipe.id)
            {
                if (record.Payer != 0UL)
                {
                    // A record of a player's craft that does not describe the running job proves nobody, and no memory of the
                    // host's own start may speak against it.
                    playerRecord = true;
                    if (RecordDescribesRunningJob(station, craft, recipe, record) &&
                        (record.State == CraftPayerCustodyState.Held || record.State == CraftPayerCustodyState.RefundOwed))
                        return record.Payer;
                }
                else if (sender != LocalSteamId && HasExactStationHeldRemovalReceipt(station, craft, recipe, custody, record))
                {
                    hostJob = true;
                    return 0UL;
                }
            }
            hostJob = !playerRecord && hostStationJobs.TryGetValue(uniqueId, out string remembered) && remembered == recipe.id &&
                CraftStationCustody.StartRecordApplies(false, recipe.is_auto, craft.HasLinkedWorker(), IsDynamicMobCraft(craft));
            return 0UL;
        }

        // Whether a custody record describes the job this station runs now: the station (identity and position), the recipe
        // and the batch. A record of an earlier job, or of one that another batch replaced, describes another job.
        private static bool RecordDescribesRunningJob(WorldGameObject station, CraftComponent craft, CraftDefinition recipe,
            CraftPayerCustodyRecord record)
        {
            if (station == null || craft == null || recipe == null || record == null ||
                record.StationUniqueId != station.unique_id ||
                !string.Equals(record.StationObjectId, station.obj_id ?? string.Empty, StringComparison.Ordinal) ||
                !string.Equals(record.StationTag, station.custom_tag ?? string.Empty, StringComparison.Ordinal) ||
                !string.Equals(record.Recipe, recipe.id, StringComparison.Ordinal) ||
                !craft.is_crafting || !ReferenceEquals(craft.current_craft, recipe) || craft.craft_amount < 1 ||
                craft.craft_amount != record.RemainingAmount || record.StartAmount < record.RemainingAmount)
                return false;
            Vector3 position = station.transform.position;
            return position.x == record.StationX && position.y == record.StationY && position.z == record.StationZ;
        }

        private static bool HasExactStationHeldRemovalReceipt(WorldGameObject station, CraftComponent craft,
            CraftDefinition recipe, CraftPayerCustodyLiveSet custody, CraftPayerCustodyRecord record)
        {
            if (station == null || craft == null || recipe == null || custody == null || record == null ||
                !ReferenceEquals(CraftPayerCustodyLiveRegistry.Current, custody) ||
                !record.IsStationHeld || record.State != CraftPayerCustodyState.Held || record.Canceller != 0UL ||
                !RecordDescribesRunningJob(station, craft, recipe, record) ||
                !CraftStationCustody.StartRecordApplies(false, recipe.is_auto, craft.HasLinkedWorker(), IsDynamicMobCraft(craft)))
                return false;

            return custody.TryGet(record.CustodyId, out CraftPayerCustodyRecord current) &&
                ReferenceEquals(current, record) && custody.TryGetByStation(station.unique_id, out current) &&
                ReferenceEquals(current, record);
        }
    }
}
