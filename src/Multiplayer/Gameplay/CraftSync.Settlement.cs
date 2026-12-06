using System;
using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum NativeStationRemovalStartOutcome
    {
        NotHandled,
        Started,
        Refused,
        Interrupted
    }

    // Phase A (A13e): when another player cancels a craft someone else paid for, the payer's materials go back
    // to the payer. The record of what a start took lives only on the game that ran it (the payer's), so that
    // game credits it to its own character and only then does the canceller end the job. Two phases:
    //
    //   1. Settle. The canceller asks the host (SettleRequest). The host checks the job, finds the payer it
    //      recorded at the start, holds the station for the canceller and orders the payer (SettleOrder). The
    //      payer's game proves the job is the one it started, credits its own record to its own inventory and
    //      consumes the record in one synchronous step (SettleResult). The host then tells the canceller to
    //      go on (SettleVerdict) and re-arms the station lease it holds for it.
    //   2. End. The canceller runs the game's own cancel under that lease. Its list of used items is empty, so
    //      the cancel drops nothing; it only ends the job.
    //
    // A failure before the credit changes nothing and the canceller is told why. A failure after it leaves the
    // job running with an empty record and the settlement remembered as done, so the next cancel goes straight
    // to phase 2. Every row ends in "kept" or "duplicate", never "gone". Host workers and automatic crafts have
    // no personal payer and keep the earlier rule: only the game that holds the record cancels.
    public partial class CraftSync
    {
        private const byte SubSettleRequest = CraftSettlementCodec.SubRequest;
        private const byte SubSettleOrder = CraftSettlementCodec.SubOrder;
        private const byte SubSettleResult = CraftSettlementCodec.SubResult;
        private const byte SubSettleVerdict = CraftSettlementCodec.SubVerdict;
        private const byte SubSettleRestore = CraftSettlementCodec.SubRestore;
        private const byte SubSettleRetire = CraftSettlementCodec.SubRetire;

        // The lease request's trailing byte: what the lease is for.
        internal const byte LeaseIntentWork = 0;
        internal const byte LeaseIntentCancel = 1;

        private const float SettlementRequestTimeoutSeconds = 8f;
        private const float SettlementRetryDelaySeconds = 2f;
        private const float SettlementReservationSeconds = 8f;
        private const float SettlementOrderLifetimeSeconds = 6f;
        private const float SettlementOrderRetrySeconds = 3f;
        private const float SettlementReplayWindowSeconds = 60f;
        private const int MaxJobPayers = 512;
        private const int MaxSettlements = 32;
        private const int MaxQueuedSettleOrders = 4;
        // Phase B STORY-03 (B2): the bound of both settlement replay tables, raised from 16 to 64 (decision H6). In memory only.
        private const int SettlementReplayMemory = 64;
        private const int MaxStartedHere = 64;
        private const int MaxSettlementGrants = 32;

        private const string ForeignCancelAwayLine = "Only the player who started this craft can cancel it while they are away.";
        private const string SettleDoneLine = "You cancelled the craft. The player who started it got their materials back.";
        private const string SettleOwnRecordGoneLine = "Your game no longer holds the materials of this craft, so it can only be finished.";
        private const string SettleNoRecordLine = "Their game no longer holds the materials of this craft, so it can only be finished.";
        private const string SettleOtherJobLine = "Their game no longer matches this craft, so nothing was changed. Try again in a moment.";
        private const string SettleBusyLine = "Their game could not take the materials back right now. Try again in a moment.";
        private const string SettleNoAnswerLine = "Their game did not answer. Try again in a moment.";
        private const string SettleTooManyLine = "Too many cancels are waiting. Try again in a moment.";
        private const string SettleUnreachableLine = "The host could not be reached for that workstation. Nothing was changed; try again.";
        private const string ForeignCancelReason = "only the player who started this craft can cancel it";

        // ── Host state ──────────────────────────────────────────────────────────────

        // Who ran the start of the job a station is working, as the host learned it from the start's claim or from
        // its own player's start. Lazily validated against the station (it must still run that recipe) and
        // replaced by the next player start; a host worker's or automatic start has no personal payer and
        // removes it.
        private sealed class JobPayer
        {
            internal ulong Payer;
            internal string RecipeId;
            internal uint StartLeaseRevision;
            // Phase B STORY-03 (B5): the operation the payer's start was bound to (0 = not known, e.g. after a restart).
            internal ulong OperationId;
        }

        private enum SettlementState : byte { Asking = 1, Settled = 2 }

        private sealed class Settlement
        {
            internal long UniqueId;
            internal CraftStateEntry Station;
            internal ulong Requester;
            internal uint RequestId;
            internal uint OrderId;
            internal JobPayer Job;
            internal ulong Payer;
            internal string RecipeId;
            internal int Amount;
            internal byte Flags;
            internal SettlementState State;
            internal float OrderedAt;
            internal bool Retried;
            internal float HostLeaseUntil;
            internal Guid CustodyId;
            // WP-6 stage 2 (iv): the restore order for this settlement was sent once.
            internal bool RestoreSent;
        }

        /// <summary>
        /// One settlement request the host held while the item hold was on: what the decision needs, captured
        /// as values. The replay re-resolves the station, the job and the payer from <see cref="Identity"/>.
        /// <see cref="Pending"/> is set only for the host's own press, which is answered through its pending entry.
        /// </summary>
        private sealed class HeldSettle
        {
            internal CraftSnapshotContext Context;
            internal ulong Sender;
            internal uint RequestId;
            internal CraftStateEntry Identity;
            internal string RecipeId;
            internal int Amount;
            internal byte Flags;
            internal ulong OperationId;
            internal float AdmittedAt;
            internal bool Local;
            internal PendingSettlement Pending;
        }

        /// <summary>Counts of held requests since the last summary line. Only the summary is logged, never a frame.</summary>
        private sealed class HeldSettleTally
        {
            internal int Applied, TimedOut, Stale, Refused, Duplicate, Dropped;
        }

        private sealed class VerdictMemo
        {
            internal ulong Requester;
            internal uint RequestId;
            internal long UniqueId;
            internal byte Outcome;
            internal float At;
        }

        private readonly Dictionary<long, JobPayer> jobPayers = new Dictionary<long, JobPayer>();
        private readonly Dictionary<long, Settlement> settlements = new Dictionary<long, Settlement>();
        private readonly List<VerdictMemo> settleVerdictMemos = new List<VerdictMemo>();

        // ── Requester state (every game, the host's own player included) ───────────

        private sealed class PendingSettlement
        {
            internal uint RequestId;
            internal float SentAt;
            internal CraftComponent Craft;
            internal CraftEventTarget Target;
            internal Action Resume;
            internal string RecipeId;
            internal int Amount;
        }

        // The lease a settlement granted for one job. The gate lets one cancel through while this game still holds
        // exactly that lease object for exactly that job, not for a while after.
        private sealed class SettlementGrant
        {
            internal ClientLease Lease;
            internal uint Revision;
            internal string RecipeId;
            internal int Amount;
        }

        private sealed class HostSettledAction
        {
            internal CraftComponent Craft;
            internal CraftEventTarget Target;
            internal Action Action;
        }

        private readonly Dictionary<long, PendingSettlement> pendingSettlements = new Dictionary<long, PendingSettlement>();
        private readonly Dictionary<long, float> settlementRetryAt = new Dictionary<long, float>();
        private readonly Dictionary<long, SettlementGrant> settlementGrants = new Dictionary<long, SettlementGrant>();

        // Phase A SAVECUT: the settlement requests the host holds while the item hold is on. One queue per CraftSync,
        // reset with the session. heldSettleKeys holds "requester:requestId" for each queued remote request, so a
        // re-sent copy is ignored and the first one answers, as an in-progress request is today.
        private const string SettleAskLane = "craft.settlement";
        private readonly SaveCutHeldQueue<HeldSettle> heldSettles = new SaveCutHeldQueue<HeldSettle>();
        private readonly HashSet<string> heldSettleKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly HeldSettleTally heldSettleTally = new HeldSettleTally();
        private SaveCutAskRegistration settleAskRegistration;
        private readonly List<HostSettledAction> hostSettledActions = new List<HostSettledAction>();

        // ── Payer state ─────────────────────────────────────────────────────────────

        // What this game's own successful start recorded: the recipe, the very list of used items the game built
        // for it and the lease revision it held. An order is honoured only against this.
        internal sealed class StartedJob
        {
            internal string RecipeId;
            internal List<Item> Used;
            internal uint LeaseRevision;
            // Set when this game's own native cancel dropped the materials of this very start at the station (a whole-batch
            // cancel, CraftSync.BatchCancel.cs). Nobody may credit the same materials again: a regular order for this recipe
            // and lease revision is answered AlreadySettled with nothing paid. A restore order is not answered by the mark (it
            // names the host's current revision and the documents of whichever job the host still owes). A new start replaces
            // the entry.
            internal bool RefundedByOwnCancel;
        }

        private sealed class SettlementCreditProof
        {
            internal CraftSync Receiver;
            internal SettleOrderJob Job;
            internal CraftSnapshotContext Context;
            internal CraftEventTarget Target;
            internal WorldGameObject Station, Player;
            internal CraftComponent Craft;
            internal CraftDefinition Recipe;
            internal StartedJob Started;
            internal List<Item> Used;
            internal Item[] UsedItems;
            internal Item Durability;
            internal ulong PayerSteamId;

            internal bool IsContextTargetCurrent()
            {
                try
                {
                    if (Receiver == null || !ReferenceEquals(Receiver, Instance) || Job == null ||
                        Job.Session == null || Context == null || Target == null ||
                        !ReferenceEquals(Context.Session, Job.Session) ||
                        Context.Session.LocalActorSteamId != PayerSteamId ||
                        !ReferenceEquals(Context.Player, Player) ||
                        !Context.IsCurrent() || !Context.Authorize(outgoing: true) ||
                        !Context.IsCurrent() || !Target.IsCurrent() ||
                        !ReferenceEquals(Target.Wgo, Station) || !ReferenceEquals(Craft?.wgo, Station) ||
                        Station == null || Station.is_removed || Station.unique_id != Job.Station.UniqueId ||
                        Station.unique_id != Target.UniqueId || Station.obj_id != Job.Station.ObjId ||
                        Station.custom_tag != Job.Station.CustomTag ||
                        !Station.transform.position.x.Equals(Job.Station.PosX) ||
                        !Station.transform.position.y.Equals(Job.Station.PosY) ||
                        !Station.transform.position.z.Equals(Job.Station.PosZ) ||
                        !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(Station.unique_id, false), Station) ||
                        !ReferenceEquals(Player?.data, Context.PlayerData) || !Context.IsCurrent())
                        return false;
                    return true;
                }
                catch (Exception) { return false; }
            }

            internal bool IsJobCurrent()
            {
                if (!IsContextTargetCurrent() || Craft == null || !Craft.is_crafting ||
                    !ReferenceEquals(Craft.current_craft, Recipe) ||
                    Recipe.id != Job.RecipeId || Craft.craft_amount != Job.Amount ||
                    !Receiver.startedHere.TryGetValue(Job.Station.UniqueId, out StartedJob current) ||
                    !ReferenceEquals(current, Started) || Started.RecipeId != Job.RecipeId ||
                    Started.LeaseRevision != Job.LeaseRevision)
                    return false;
                return true;
            }

            internal bool IsCreditCurrent()
            {
                if (!IsJobCurrent() || !ReferenceEquals(Started.Used, Used) || Used == null ||
                    Used.Count == 0 || UsedItems == null || Used.Count != UsedItems.Length ||
                    !ReferenceEquals(StartUsedItemsField?.GetValue(Craft), Used) ||
                    !ReferenceEquals(StartDurabilityItemField?.GetValue(Craft), Durability)) return false;
                for (int i = 0; i < UsedItems.Length; i++)
                    if (!ReferenceEquals(Used[i], UsedItems[i])) return false;
                return true;
            }

            internal bool IsAfterUsedClearCurrent(List<Item> emptyUsed)
            {
                return IsJobCurrent() && ReferenceEquals(StartUsedItemsField?.GetValue(Craft), emptyUsed);
            }
        }

        private sealed class SettleOrderJob
        {
            internal uint OrderId;
            internal CraftStateEntry Station;
            internal string RecipeId;
            internal int Amount;
            internal uint LeaseRevision;
            internal ulong Requester;
            internal byte Flags;
            internal float ReceivedAt;
            internal ActorOperationSessionBinding Session;
            internal bool Local;
            // WP-6 stage 2 (iii-a): the payer's custody id from the order; all zero means no custody record.
            internal Guid CustodyId;
            // Phase B STORY-03 (B5): the operation of the job the order names (0 = none known).
            internal ulong OperationId;
            // WP-6 stage 2 (iv): a restore order carries the record's documents and durability; Restore is set only by
            // HandleSettleRestore after the authenticated host check.
            internal bool Restore;
            internal byte DurabilityIndex = CraftPayerCustodyRecord.NoDurabilityItem;
            internal int DurabilityCredit;
            internal List<byte[]> RestoreDocuments;
        }

        private sealed class SettleExecution
        {
            internal byte Outcome;
            internal int Credited;
            internal byte Overflow;
            internal ulong RefundOpId;
        }

        private sealed class AppliedSettleOrder
        {
            internal ulong OperationId;
            internal uint OrderId;
            internal long UniqueId;
            internal uint LeaseRevision;
            internal ActorOperationSessionBinding Session;
            internal ulong PayerSteamId;
            internal CraftStateEntry Station;
            internal string RecipeId;
            internal int Amount;
            internal int Credited;
            internal byte Overflow;
            internal ulong RefundOpId;
        }

        private readonly Dictionary<long, StartedJob> startedHere = new Dictionary<long, StartedJob>();
        private readonly List<SettleOrderJob> settleOrders = new List<SettleOrderJob>();
        private readonly List<AppliedSettleOrder> appliedSettleOrders = new List<AppliedSettleOrder>();
        // Phase B STORY-03 (B3): the operation ids the payers' starts were bound to, for this session only.
        private readonly CraftStartOperationLedger startOperations = new CraftStartOperationLedger();

        // Phase A WP-6 stage 1: the custody of the materials the HOST paid for. The document hooks are set by the
        // product runtime (CraftPayerCustodyRuntime); with a null hook nothing is recorded and the craft runs as before.
        // custodyStarts names the started job that each record of this process was made for.
        internal static Func<Item, byte[]> PayerDocumentWriter;
        internal static Func<byte[], Item> PayerDocumentReader;

        /// <summary>Installs the item document codec of the host's custody; null for both removes it.</summary>
        internal static void InstallPayerDocumentCodec(Func<Item, byte[]> writer, Func<byte[], Item> reader)
        {
            PayerDocumentWriter = writer;
            PayerDocumentReader = reader;
        }
        private readonly Dictionary<long, StartedJob> custodyStarts = new Dictionary<long, StartedJob>();

        // ── The rule the cancel gate asks ───────────────────────────────────────────

        internal static bool RecipeTakesMaterials(CraftDefinition recipe) =>
            recipe != null && !recipe.IsBodyPartExtractionCraft() && !recipe.IsBodyPartInsertionCraft() &&
            recipe.needs != null && recipe.needs.Count > 0;

        /// <summary>
        /// Whether this game holds the lease a settlement granted it for exactly the job now running at the
        /// station: the same lease object it installed from the verdict, not expired, for the recipe and amount
        /// the settlement named. The host's own player holds it as the settlement it asked for, settled and not
        /// lapsed. Nothing else lets a cancel of another player's paid craft through.
        /// </summary>
        internal bool HoldsSettlementLease(CraftComponent craft)
        {
            try
            {
                if (craft?.wgo == null || !craft.is_crafting || craft.current_craft == null) return false;
                long uniqueId = craft.wgo.unique_id;
                float now = Time.realtimeSinceStartup;
                if (IsHost)
                {
                    return settlements.TryGetValue(uniqueId, out Settlement settlement) &&
                        settlement.State == SettlementState.Settled && settlement.Requester == LocalSteamId &&
                        settlement.HostLeaseUntil > now && locallyOwnedCrafts.Contains(uniqueId) &&
                        IsSettlementJobCurrent(settlement, craft);
                }
                return settlementGrants.TryGetValue(uniqueId, out SettlementGrant grant) &&
                    clientStationLeases.TryGetValue(uniqueId, out ClientLease current) &&
                    ReferenceEquals(current, grant.Lease) && current.Revision == grant.Revision &&
                    now < current.ExpiresAt && locallyOwnedCrafts.Contains(uniqueId) &&
                    craft.current_craft.id == grant.RecipeId && craft.craft_amount == grant.Amount;
            }
            catch (Exception) { return false; }
        }

        private ulong LocalSteamId
        {
            get
            {
                try { return SteamUser.GetSteamID().m_SteamID; }
                catch (Exception) { return 0UL; }
            }
        }

        // Operation identity: a cancel names a nonzero operation. Where this host knows the job's operation, the request must name
        // that operation, bound to the payer's start for this station and recipe. A host that does not know it (after a restart)
        // takes the canceller's id: the payer's own record then refuses a foreign one (ResultOtherJob).
        private bool IsSettleOperationCurrent(JobPayer job, long uniqueId, string recipeId, ulong operationId) =>
            job != null && operationId != 0UL && job.RecipeId == recipeId &&
            (job.OperationId == 0UL ||
                (job.OperationId == operationId && startOperations.IsBoundTo(job.Payer, operationId, uniqueId, recipeId)));

        private static bool IsSettlementJobCurrent(Settlement settlement, CraftComponent craft) =>
            craft != null && craft.is_crafting && craft.current_craft != null &&
            craft.current_craft.id == settlement.RecipeId && craft.craft_amount == settlement.Amount;

        // ── Requester: the gate asked for a cancel this game cannot make whole ─────

        /// <summary>
        /// The game's cancel, delete of the running entry or confirmed dialog found no record of the materials on
        /// this game. Ask the host to settle with the payer first; keep the player's action and run it once the
        /// host says the materials are back with their payer. One request per station at a time. Never throws.
        /// </summary>
        private void BeginForeignCancel(CraftComponent craft, CraftEventTarget target, Action resume, byte flags)
        {
            if (resume == null)
            {
                LogForeignCancelRefused(craft, target);
                return;
            }
            long uniqueId = target.UniqueId;
            float now = Time.realtimeSinceStartup;
            // An earlier press is waiting for its answer, or was refused a moment ago.
            if (pendingSettlements.ContainsKey(uniqueId)) return;
            if (settlementRetryAt.TryGetValue(uniqueId, out float retryAt))
            {
                if (now < retryAt) return;
                settlementRetryAt.Remove(uniqueId);
            }
            if (pendingSettlements.Count >= MaxSettlements)
            {
                TryShowStationRefusal(uniqueId, SettleTooManyLine, "Wait a moment");
                return;
            }
            CraftDefinition recipe = craft.current_craft;
            string recipeId = recipe?.id ?? string.Empty;
            int amount = craft.craft_amount;
            ulong operationId = JobOperationOf(uniqueId, recipeId);
            var pending = new PendingSettlement
            {
                SentAt = now, Craft = craft, Target = target, Resume = resume, RecipeId = recipeId, Amount = amount
            };
            if (IsHost)
            {
                pendingSettlements[uniqueId] = pending;
                var identity = new CraftStateEntry
                {
                    UniqueId = uniqueId, ObjId = craft.wgo.obj_id ?? string.Empty,
                    CustomTag = craft.wgo.custom_tag ?? string.Empty,
                    PosX = craft.wgo.transform.position.x, PosY = craft.wgo.transform.position.y,
                    PosZ = craft.wgo.transform.position.z
                };
                HostBeginSettlement(target.Context, LocalSteamId, 0U, identity, recipeId, amount, flags, operationId);
                return;
            }
            if (!target.Context.Sequences.AuthorityIds.TryAllocateRequest(out uint requestId))
            {
                WarnCraftSnapshot("Craft request identity limit reached; reload the campaign before requesting more work.");
                ShowStationRefusal(
                    "Craft request limit reached. Reload the campaign before starting more workstation work.",
                    "Limit reached");
                return;
            }
            pending.RequestId = requestId;
            pendingSettlements[uniqueId] = pending;
            bool sent = SendCraftEvent(target.Context, SubSettleRequest, bw =>
            {
                bw.Write(requestId);
                WriteStationIdentity(bw, craft);
                bw.Write(recipeId);
                bw.Write(amount);
                bw.Write(flags);
                // Operation identity: the operation this game sees on the station's running job (0 when it sees none).
                bw.Write(operationId);
                if (!target.IsCurrent() || craft.current_craft != recipe || craft.craft_amount != amount)
                    throw new InvalidOperationException("Craft settlement target changed during capture.");
            }, () => target.IsCurrent() && ReferenceEquals(craft.current_craft, recipe) && craft.craft_amount == amount);
            if (!sent)
            {
                pendingSettlements.Remove(uniqueId);
                if (target.IsCurrent()) TryShowStationRefusal(uniqueId, SettleUnreachableLine, "Can't reach host");
            }
        }

        // The cancel dialog of a craft whose materials another player's game holds: its first confirmation starts
        // the settlement and closes the dialog; the queue clear, the cancel and the game's continuation run once
        // the host says the materials are back, through the ordinary confirmation under the settlement's lease.
        private void ConfirmForeignStationCancelDialog(StationCancelDialogProof proof)
        {
            if (!AuthorizeStationCancelDialogTarget(proof) || !IsStationCancelDialogStateCurrent(proof))
            {
                if (proof?.Target != null && AuthorizeStationCancelDialogTarget(proof))
                    LogCancelRefused(proof.Craft, proof.Target);
                CraftGUI.RestoreFocusAfterDialogWindow();
                return;
            }
            BeginForeignCancel(proof.Craft, proof.Target, () => ContinueForeignStationCancelDialog(proof), 0);
            CraftGUI.RestoreFocusAfterDialogWindow();
        }

        private void ContinueForeignStationCancelDialog(StationCancelDialogProof proof)
        {
            if (proof?.Craft == null || !HoldsSettlementLease(proof.Craft))
            {
                if (proof?.Craft != null) ReleaseUnusedStationLease(proof.Craft);
                return;
            }
            if (!IsHost)
            {
                if (!clientStationLeases.TryGetValue(proof.Target.UniqueId, out ClientLease lease)) return;
                proof.Lease = lease;
                proof.LeaseRevision = lease.Revision;
            }
            ConfirmStationCancelDialog(proof);
        }

        // ── Host: the canceller's request ──────────────────────────────────────────

        private void HandleSettleRequest(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)
        {
            uint requestId = reader.ReadUInt32();
            long uniqueId = reader.ReadInt64();
            string objId = BoundedBinaryReads.ReadString(reader);
            string customTag = BoundedBinaryReads.ReadString(reader);
            var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            string craftId = BoundedBinaryReads.ReadString(reader);
            int amount = reader.ReadInt32();
            byte flags = reader.ReadByte();
            ulong operationId = reader.ReadUInt64();

            if (requestId == 0U || !context.Host || !context.Authorize()) return;
            // K-Q4: a station-held craft is cancelled by the host alone. Another player's request is refused, and nothing changes.
            CraftPayerCustodyLiveSet stationCustody = CraftPayerCustodyLiveRegistry.Current;
            if (stationCustody != null && stationCustody.TryGetByStation(uniqueId, out CraftPayerCustodyRecord stationRecord) &&
                !CraftStationCustody.AdmitsCanceller(stationRecord, senderID.m_SteamID, LocalSteamId))
            {
                AnswerSettlement(context, senderID.m_SteamID, requestId, uniqueId, CraftSettlementCodec.VerdictDeclinedNoRecord, 0U,
                    "station custody: only the host cancels this craft");
                return;
            }
            var identity = new CraftStateEntry
            {
                UniqueId = uniqueId, ObjId = objId, CustomTag = customTag,
                PosX = position.x, PosY = position.y, PosZ = position.z
            };
            HostBeginSettlement(context, senderID.m_SteamID, requestId, identity, craftId, amount, flags, operationId);
        }

        /// <summary>
        /// Host: judge one canceller's request, hold the station for it and order the payer (phase 1), or answer
        /// at once. The host's own player enters here with request id zero and gets its answer through the same
        /// code. Every refusal is a verdict; nothing changes on a refusal.
        /// </summary>
        private void HostBeginSettlement(CraftSnapshotContext context, ulong requester, uint requestId,
            CraftStateEntry identity, string recipeId, int amount, byte flags, ulong operationId, bool replay = false)
        {
            bool local = requestId == 0U;
            float now = Time.realtimeSinceStartup;
            if (!local && TryAnswerFromMemo(context, requester, requestId, now)) return;

            if (!TryResolveCraftEventTarget(context, identity, out WorldGameObject wgo, out CraftComponent craft,
                    out CraftEventTarget target) || wgo == null || craft == null || !target.IsCurrent())
            {
                if (EventIsCurrent(context, target)) AnswerSettlement(context, requester, requestId, identity.UniqueId,
                    CraftSettlementCodec.VerdictStateChanged, 0U, "station not found");
                return;
            }
            long uniqueId = wgo.unique_id;
            // Phase A SAVECUT: the sender, the session and the target are checked; nothing has been decided or changed.
            // While the item hold is on, or an earlier request waits, this one waits too, in arrival order.
            // A replayed request has already passed the admission and is decided now, not held again.
            if (!replay && (SaveCutItemHold.IsHolding || heldSettles.HasPending))
            {
                HoldSettle(context, requester, requestId, identity, recipeId, amount, flags, operationId, local, uniqueId, now);
                return;
            }
            ExpireRemoteLease(uniqueId, now);
            if (!target.IsCurrent()) return;
            PruneSettlements();

            // The station and the job: this lane arbitrates it, and it runs the recipe and amount the request named.
            if (!ShouldArbitrateStation(craft, craft.current_craft) || !IsCraftingRecipe(craft, recipeId) ||
                craft.craft_amount != amount || !RecipeTakesMaterials(craft.current_craft))
            {
                AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictStateChanged,
                    0U, "job changed");
                return;
            }

            bool hasSettlement = settlements.TryGetValue(uniqueId, out Settlement existing);
            JobPayer job = null;
            bool jobKnown = jobPayers.TryGetValue(uniqueId, out job) && job.RecipeId == recipeId;
            if (!jobKnown && RestoreHostPayerFromCustody(uniqueId, recipeId))
                jobKnown = jobPayers.TryGetValue(uniqueId, out job) && job.RecipeId == recipeId;
            // Operation identity: a cancel names the operation it means, and only the job that runs that operation, bound to its
            // payer, is cancelled. A stale, foreign or unknown operation changes nothing.
            if (jobKnown && !IsSettleOperationCurrent(job, uniqueId, recipeId, operationId))
            {
                AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictStateChanged,
                    0U, "operation changed");
                return;
            }
            if (hasSettlement && !(jobKnown && ReferenceEquals(existing.Job, job)))
            {
                // The settlement belongs to a job that is gone.
                settlements.Remove(uniqueId);
                hasSettlement = false;
                existing = null;
            }
            if (hasSettlement && existing.State == SettlementState.Asking)
            {
                // The same canceller asking again while its first request is out: that request answers. Another
                // canceller is told the station is busy.
                if (existing.Requester != requester)
                    AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictInUse, 0U,
                        "settlement in progress");
                return;
            }

            bool settled = hasSettlement && existing.State == SettlementState.Settled;
            bool payerAway = false;
            if (!settled)
            {
                if (!jobKnown)
                {
                    AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictPayerUnknown,
                        0U, "no recorded payer");
                    return;
                }
                if (job.Payer == requester)
                {
                    AnswerSettlement(context, requester, requestId, uniqueId,
                        CraftSettlementCodec.VerdictPayerIsRequester, 0U, "payer asked for its own record");
                    return;
                }
                bool payerIsHost = job.Payer == context.HostId.m_SteamID;
                payerAway = !payerIsHost && (context.Online == null || !context.Online.IsRemotePlayer(new CSteamID(job.Payer)));
                // Note DV: a payer that is away admits another player's cancel only when its record judges so (no side effect
                // here; the mark happens below, after the station is held). Any other case keeps the refusal.
                if (payerAway && !AwayCancelRecord(context, job, requester, uniqueId, recipeId, false, out _))
                {
                    AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictPayerAway,
                        0U, "payer away");
                    return;
                }
                if (settlements.Count >= MaxSettlements || HasOutstandingOrder(job.Payer))
                {
                    AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictRate, 0U,
                        "settlement limit");
                    return;
                }
            }

            // The station must be free for this canceller: no other holder, no hold across an item boundary, and
            // no change the host has not sent yet (a grant now would let a remote canceller act on an older state;
            // the host's own player has the newest state by definition and cancels natively on it today).
            bool requesterIsHost = requester == context.HostId.m_SteamID;
            bool remoteBusy = remoteCraftAuthority.TryGetValue(uniqueId, out ulong owner) && owner != requester;
            bool sameOwner = remoteCraftAuthority.TryGetValue(uniqueId, out owner) && owner == requester;
            bool localBusy = locallyOwnedCrafts.Contains(uniqueId) && !requesterIsHost;
            bool releasedBusy = TryGetItemBoundaryHold(target, now, out ReleasedRemoteLease hold) &&
                hold.OwnerSteamId != requester;
            bool hostBoundaryBusy = !requesterIsHost && HoldsOwnItemBoundary(target, now, out _);
            if (remoteBusy || localBusy || releasedBusy || hostBoundaryBusy)
            {
                AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictInUse, 0U,
                    "station in use");
                return;
            }
            bool ownUnsent = sameOwner || (!unsentHostChanges.Contains(uniqueId) &&
                recentlyReleasedRemoteLeases.TryGetValue(uniqueId, out ReleasedRemoteLease lastRelease) &&
                lastRelease.OwnerSteamId == requester);
            if (!requesterIsHost && dirtyWgoUniqueIds.Contains(uniqueId) && !ownUnsent)
            {
                AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictStateChanged,
                    0U, StationStatePendingReason);
                return;
            }

            // Hold the station for the canceller from now on, without telling it: another player's request is
            // refused as in use, and the payer's own cannot interleave.
            if (!TakeStationForSettlement(context, requester, requesterIsHost, wgo, uniqueId, now, out uint revision))
            {
                AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictRate, 0U,
                    CraftIdentityExhaustedReason);
                return;
            }

            if (settled)
            {
                existing.Requester = requester;
                existing.RequestId = requestId;
                ProceedSettlement(context, existing, revision);
                return;
            }
            if (payerAway)
            {
                // Note DV: the payer is away and its record admitted the cancel. The record is marked owed to the payer here,
                // after the station is held, so a failed mark releases the station and refuses. No order is sent: the payer's
                // next bind carries the restore (TickAwayRestores). The canceller cancels under the lease granted now.
                if (!AwayCancelRecord(context, job, requester, uniqueId, recipeId, true, out Guid awayCustody))
                {
                    ReleaseSettlementStation(requester, requesterIsHost, uniqueId);
                    AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictPayerAway,
                        0U, "payer away");
                    return;
                }
                settlements[uniqueId] = new Settlement
                {
                    UniqueId = uniqueId, Station = CloneStationIdentity(wgo), Requester = requester,
                    RequestId = requestId, OrderId = 0U, Job = job, Payer = job.Payer, RecipeId = recipeId,
                    Amount = amount, Flags = flags, State = SettlementState.Settled, OrderedAt = now, CustodyId = awayCustody
                };
                ProceedSettlement(context, settlements[uniqueId], revision);
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Admitted the cancel of {wgo.obj_id} (uid={uniqueId}) by {requester} while payer {job.Payer} is away; " +
                    "its materials are owed to the payer at its next bind");
                return;
            }
            if (!context.Sequences.AuthorityIds.TryAllocateRequest(out uint orderId))
            {
                ReleaseSettlementStation(requester, requesterIsHost, uniqueId);
                AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictRate, 0U,
                    CraftIdentityExhaustedReason);
                return;
            }
            var settlement = new Settlement
            {
                UniqueId = uniqueId, Station = CloneStationIdentity(wgo), Requester = requester,
                RequestId = requestId, OrderId = orderId, Job = job, Payer = job.Payer, RecipeId = recipeId,
                Amount = amount, Flags = flags, State = SettlementState.Asking, OrderedAt = now
            };
            if (settlement.Payer == context.HostId.m_SteamID)
            {
                // Stage 1: the host's own record moves to refund-owed here, before the order; the credit and the
                // retire happen together in ExecuteSettleOrder, and a RefundOwed without its order reverts (the tick).
                CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
                if (custody != null && custody.TryGetByStation(uniqueId, out CraftPayerCustodyRecord held) &&
                    held.State == CraftPayerCustodyState.Held)
                {
                    if (!custody.TryMarkRefundOwed(held.CustodyId, requester))
                    {
                        ReleaseSettlementStation(requester, requesterIsHost, uniqueId);
                        AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictStateChanged,
                            0U, "materials changed");
                        return;
                    }
                    settlement.CustodyId = held.CustodyId;
                }
            }
            else
            {
                // WP-6 stage 2 (iii-b): a member's record is marked RefundOwed for this canceller before its order, or
                // refused for another canceller. No record means zero: today's credit, no marker. The payer must still
                // be present at the mark (break 15); a payer away is refused before any mark and its record stays Held.
                bool payerPresent = context.Online != null &&
                    context.Online.IsRemotePlayer(new CSteamID(settlement.Payer));
                if (CraftPayerMemberCustody.OrderStep(payerPresent) == MemberOrderStep.PayerAway)
                {
                    ReleaseSettlementStation(requester, requesterIsHost, uniqueId);
                    AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictPayerAway,
                        0U, "payer away at the mark");
                    return;
                }
                if (!CraftPayerMemberCustody.MarkForOrder(CraftPayerCustodyLiveRegistry.Current, uniqueId,
                        settlement.Payer, requester, out Guid orderCustody))
                {
                    ReleaseSettlementStation(requester, requesterIsHost, uniqueId);
                    AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictStateChanged,
                        0U, "materials changed");
                    return;
                }
                settlement.CustodyId = orderCustody;
            }
            settlements[uniqueId] = settlement;
            if (settlement.Payer == context.HostId.m_SteamID) QueueSettleOrder(OrderJobOf(settlement, context, true));
            else SendSettleOrder(context, settlement);
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Ordered payer {settlement.Payer} to take back its materials for {wgo.obj_id} " +
                $"(uid={uniqueId}, order={orderId}) for canceller {requester}");
        }

        private static CraftStateEntry CloneStationIdentity(WorldGameObject wgo) => new CraftStateEntry
        {
            UniqueId = wgo.unique_id, ObjId = wgo.obj_id ?? string.Empty, CustomTag = wgo.custom_tag ?? string.Empty,
            PosX = wgo.transform.position.x, PosY = wgo.transform.position.y, PosZ = wgo.transform.position.z
        };

        private bool HasOutstandingOrder(ulong payer)
        {
            foreach (KeyValuePair<long, Settlement> pair in settlements)
                if (pair.Value.State == SettlementState.Asking && pair.Value.Payer == payer) return true;
            return false;
        }

        // The host holds the station for the canceller. A remote canceller gets the lease the way a granted
        // request does, for the short reservation until the verdict re-arms it; the host's own player holds it
        // as its own. False when the station's lease identities are used up.
        private bool TakeStationForSettlement(CraftSnapshotContext context, ulong requester, bool requesterIsHost,
            WorldGameObject wgo, long uniqueId, float now, out uint revision)
        {
            revision = 0U;
            if (requesterIsHost)
            {
                locallyOwnedCrafts.Add(uniqueId);
                localAuthorityReleaseAt.Remove(uniqueId);
                recentlyReleasedRemoteLeases.Remove(uniqueId);
                return true;
            }
            revision = stationLeaseRevisions.TryGetValue(uniqueId, out uint current) ? current : 0U;
            bool sameOwner = remoteCraftAuthority.TryGetValue(uniqueId, out ulong owner) && owner == requester;
            if ((!sameOwner || revision == 0U)
                ? !context.Sequences.AuthorityIds.TryAllocateLease(uniqueId, out revision)
                : revision == uint.MaxValue)
                return false;
            locallyOwnedCrafts.Remove(uniqueId);
            localAuthorityReleaseAt.Remove(uniqueId);
            recentlyReleasedRemoteLeases.Remove(uniqueId);
            ForgetCraftRefreshTarget(wgo);
            remoteCraftAuthority[uniqueId] = requester;
            remoteUnversionedCraftAuthority.Remove(uniqueId);
            remoteCraftAuthorityExpiresAt[uniqueId] = now + SettlementReservationSeconds;
            return true;
        }

        // The host lets go of a station it held for a settlement that did not go on. Nothing the canceller or the
        // payer owns changed, so no state is sent.
        private void ReleaseSettlementStation(ulong requester, bool requesterIsHost, long uniqueId)
        {
            if (requesterIsHost)
            {
                if (locallyOwnedCrafts.Remove(uniqueId)) IncrementLeaseRevision(uniqueId);
                localAuthorityReleaseAt.Remove(uniqueId);
                return;
            }
            if (!remoteCraftAuthority.TryGetValue(uniqueId, out ulong owner) || owner != requester) return;
            remoteCraftAuthority.Remove(uniqueId);
            remoteUnversionedCraftAuthority.Remove(uniqueId);
            remoteCraftAuthorityExpiresAt.Remove(uniqueId);
            IncrementLeaseRevision(uniqueId);
        }

        // ── Host: orders, results, verdicts ────────────────────────────────────────

        private SettleOrderJob OrderJobOf(Settlement settlement, CraftSnapshotContext context, bool local) =>
            new SettleOrderJob
            {
                OrderId = settlement.OrderId, Station = settlement.Station, RecipeId = settlement.RecipeId,
                Amount = settlement.Amount, LeaseRevision = settlement.Job.StartLeaseRevision, OperationId = settlement.Job.OperationId,
                Requester = settlement.Requester, Flags = settlement.Flags, ReceivedAt = Time.realtimeSinceStartup,
                Session = context.Session, Local = local
            };

        private bool SendSettleOrder(CraftSnapshotContext context, Settlement settlement)
        {
            return SendCraftEvent(context, SubSettleOrder, bw =>
            {
                bw.Write(settlement.Payer);
                bw.Write(settlement.OrderId);
                WriteSettlementStation(bw, settlement.Station);
                bw.Write(settlement.RecipeId);
                bw.Write(settlement.Amount);
                bw.Write(settlement.Job.StartLeaseRevision);
                bw.Write(settlement.Requester);
                bw.Write(settlement.Flags);
                // Phase B STORY-03 (B5): the order names the operation of its job (0 when the host does not know it).
                bw.Write(settlement.Job.OperationId);
                CraftSettlementCodec.WriteOrderCustodyId(bw, settlement.CustodyId);
            }, () => context.IsCurrent());
        }

        // Note DV, the payer's bind pass. A record owed to a payer is restored to it once the payer is present again: the host
        // sends the restore order (subtype 10) with the record's documents, the payer credits them through its restore path
        // and marker, and its result retires the record (ApplyAwayRestoreResult). Until a matching result, the order is sent
        // again every AwayRestoreRetrySeconds; a repeat is answered AlreadySettled by the payer's marker, never credited twice.
        private sealed class AwayRestoreOrder
        {
            internal Guid CustodyId;
            internal ulong Payer;
            internal ulong Canceller;
            internal long UniqueId;
            internal float NextAt;
        }

        private const float AwayRestoreRetrySeconds = 2f;
        // The sends for one bind: after this many unanswered orders the host waits for the payer's next bind (note DI's bound).
        private const int AwayRestoreMaxAttempts = 30;
        private readonly Dictionary<uint, AwayRestoreOrder> awayRestoreOrders = new Dictionary<uint, AwayRestoreOrder>();
        private readonly Dictionary<Guid, int> awayRestoreAttempts = new Dictionary<Guid, int>();

        private void TickAwayRestores(float now)
        {
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null) return;
            var owed = new HashSet<Guid>();
            var due = new List<CraftPayerCustodyRecord>();
            var absent = new List<Guid>();
            foreach (CraftPayerCustodyRecord record in custody.Entries())
            {
                if (!CraftPayerMemberCustody.IsOwedToAway(record)) continue;
                owed.Add(record.CustodyId);
                // A payer that is not present gets no restore; its next bind starts the sends again from the beginning.
                if (!IsAwayPayerPresent(record.Payer)) { absent.Add(record.CustodyId); continue; }
                if (HasAwayRestoreDue(record.CustodyId, now)) continue;
                due.Add(record);
            }
            foreach (Guid id in absent) awayRestoreAttempts.Remove(id);
            var stale = new List<uint>();
            foreach (KeyValuePair<uint, AwayRestoreOrder> pair in awayRestoreOrders)
                if (!owed.Contains(pair.Value.CustodyId)) stale.Add(pair.Key);
            foreach (uint key in stale) awayRestoreOrders.Remove(key);
            if (due.Count == 0) return;
            if (!TryCaptureCraftSessionContext(CSteamID.Nil, out CraftSnapshotContext context, authenticate: false) ||
                !context.Host || context.Online == null) return;
            foreach (CraftPayerCustodyRecord record in due)
            {
                int attempts;
                awayRestoreAttempts.TryGetValue(record.CustodyId, out attempts);
                if (attempts >= AwayRestoreMaxAttempts) continue;
                if (SendAwayRestore(context, record, now)) awayRestoreAttempts[record.CustodyId] = attempts + 1;
            }
        }

        private bool IsAwayPayerPresent(ulong payer)
        {
            if (!TryCaptureCraftSessionContext(CSteamID.Nil, out CraftSnapshotContext context, authenticate: false) ||
                context.Online == null) return false;
            return context.Online.IsRemotePlayer(new CSteamID(payer));
        }

        private bool HasAwayRestoreDue(Guid custodyId, float now)
        {
            foreach (AwayRestoreOrder order in awayRestoreOrders.Values)
                if (order.CustodyId == custodyId && now < order.NextAt) return true;
            return false;
        }

        private bool SendAwayRestore(CraftSnapshotContext context, CraftPayerCustodyRecord record, float now)
        {
            var documents = new List<byte[]>(record.DocumentCount);
            for (int i = 0; i < record.DocumentCount; i++) documents.Add(record.GetDocument(i));
            using (var probe = new MemoryStream())
            using (var probeWriter = new BinaryWriter(probe))
            {
                if (!CraftSettlementCodec.TryWriteRestoreTail(probeWriter, record.DurabilityIndex, record.DurabilityCredit,
                        documents)) return false;
            }
            if (!context.Sequences.AuthorityIds.TryAllocateRequest(out uint orderId)) return false;
            // A restore names a live station revision (the decoder refuses zero); the payer's credit does not read it.
            uint revision = stationLeaseRevisions.TryGetValue(record.StationUniqueId, out uint known) &&
                known != 0U && known != uint.MaxValue ? known : 1U;
            var station = new CraftStateEntry
            {
                UniqueId = record.StationUniqueId, ObjId = record.StationObjectId, CustomTag = record.StationTag,
                PosX = record.StationX, PosY = record.StationY, PosZ = record.StationZ
            };
            bool sent = SendCraftEvent(context, SubSettleRestore, bw =>
            {
                bw.Write(record.Payer);
                bw.Write(orderId);
                WriteSettlementStation(bw, station);
                bw.Write(record.Recipe);
                bw.Write(record.StartAmount);
                bw.Write(revision);
                bw.Write(record.Canceller);
                bw.Write((byte)0);
                bw.Write(0UL);
                CraftSettlementCodec.WriteOrderCustodyId(bw, record.CustodyId);
                CraftSettlementCodec.TryWriteRestoreTail(bw, record.DurabilityIndex, record.DurabilityCredit, documents);
            }, () => context.IsCurrent());
            if (!sent) return false;
            foreach (KeyValuePair<uint, AwayRestoreOrder> pair in new List<KeyValuePair<uint, AwayRestoreOrder>>(awayRestoreOrders))
                if (pair.Value.CustodyId == record.CustodyId) awayRestoreOrders.Remove(pair.Key);
            awayRestoreOrders[orderId] = new AwayRestoreOrder
            {
                CustodyId = record.CustodyId, Payer = record.Payer, Canceller = record.Canceller,
                UniqueId = record.StationUniqueId, NextAt = now + AwayRestoreRetrySeconds
            };
            return true;
        }

        // The payer's answer to a bind restore. Only the payer the order names, for its station, with the operation the order
        // carried (none), counts. Settled and AlreadySettled retire the owed record once; any other answer keeps it for a resend.
        private void ApplyAwayRestoreResult(AwayRestoreOrder order, ulong sender, long uniqueId, byte outcome, ulong operationId)
        {
            if (order.Payer != sender || order.UniqueId != uniqueId || operationId != 0UL)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Ignored a restore result from {sender} that names another record (uid={uniqueId}).");
                return;
            }
            if (outcome != CraftSettlementCodec.ResultSettled && outcome != CraftSettlementCodec.ResultAlreadySettled) return;
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (CraftPayerMemberCustody.RetireOwedToAwayOnResult(custody, order.CustodyId, order.Payer, order.Canceller, uniqueId,
                    outcome, CraftSettlementCodec.ResultSettled, CraftSettlementCodec.ResultAlreadySettled))
                CraftRetireNoticeBook.Shared.Retired(order.Payer, order.CustodyId, uniqueId);
            var done = new List<uint>();
            foreach (KeyValuePair<uint, AwayRestoreOrder> pair in awayRestoreOrders)
                if (pair.Value.CustodyId == order.CustodyId) done.Add(pair.Key);
            foreach (uint key in done) awayRestoreOrders.Remove(key);
            awayRestoreAttempts.Remove(order.CustodyId);
        }

        // Note DV: the away-cancel gate over the station's record. With mark false it only judges; with mark true it also moves
        // the record to owed-to-away. Every condition is CraftPayerMemberCustody.AdmitAwayCancel; any other case is false.
        private static bool AwayCancelRecord(CraftSnapshotContext context, JobPayer job, ulong requester, long uniqueId,
            string recipeId, bool mark, out Guid custodyId)
        {
            custodyId = Guid.Empty;
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || job == null || !custody.TryGetByStation(uniqueId, out CraftPayerCustodyRecord held) ||
                !CraftPayerMemberCustody.AdmitAwayCancel(held, true, context.IsCurrent(), job.Payer, requester, uniqueId,
                    recipeId)) return false;
            if (mark && !custody.TryMarkOwedToAway(held.CustodyId, requester, job.Payer, uniqueId, recipeId)) return false;
            custodyId = held.CustodyId;
            return true;
        }

        private static void WriteSettlementStation(BinaryWriter writer, CraftStateEntry station)
        {
            writer.Write(station.UniqueId);
            writer.Write(station.ObjId ?? string.Empty);
            writer.Write(station.CustomTag ?? string.Empty);
            writer.Write(station.PosX);
            writer.Write(station.PosY);
            writer.Write(station.PosZ);
        }

        private void HandleSettleResult(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)
        {
            uint orderId = reader.ReadUInt32();
            long uniqueId = reader.ReadInt64();
            uint leaseRevision = reader.ReadUInt32();
            byte outcome = reader.ReadByte();
            byte credited = reader.ReadByte();
            byte overflow = reader.ReadByte();
            ulong refundOpId = reader.ReadUInt64();
            ulong operationId = reader.ReadUInt64();

            if (!context.Host || !context.Authorize()) return;
            if (awayRestoreOrders.TryGetValue(orderId, out AwayRestoreOrder awayOrder))
            {
                ApplyAwayRestoreResult(awayOrder, senderID.m_SteamID, uniqueId, outcome, operationId);
                return;
            }
            // Only the payer the host ordered, answering exactly that order for exactly that job, counts. A result that names
            // another operation than the order's is refused: the job it answers is not the one the host ordered.
            if (!settlements.TryGetValue(uniqueId, out Settlement settlement) ||
                settlement.State != SettlementState.Asking || settlement.Payer != senderID.m_SteamID ||
                settlement.OrderId != orderId || settlement.Job.StartLeaseRevision != leaseRevision ||
                settlement.Job.OperationId != operationId)
            {
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Ignored a settlement result from {senderID.m_SteamID} that matches no open order " +
                    $"(uid={uniqueId}, order={orderId})");
                return;
            }
            ApplySettleResult(context, settlement, outcome, credited, overflow, refundOpId);
        }

        private void ApplySettleResult(CraftSnapshotContext context, Settlement settlement, byte outcome, int credited,
            byte overflow, ulong refundOpId)
        {
            long uniqueId = settlement.UniqueId;
            bool requesterIsHost = settlement.Requester == context.HostId.m_SteamID;
            // WP-6 stage 2 (iv): a member payer whose game no longer holds the start answers NoRecord. Its record is
            // RefundOwed, so the host sends the restore order once, under the same order id, and waits for that answer.
            if (outcome == CraftSettlementCodec.ResultNoRecord && settlement.Payer != context.HostId.m_SteamID &&
                settlement.CustodyId != Guid.Empty && !settlement.RestoreSent && TrySendRestoreOrder(context, settlement))
                return;
            if ((outcome == CraftSettlementCodec.ResultSettled || outcome == CraftSettlementCodec.ResultAlreadySettled) &&
                settlement.Payer != context.HostId.m_SteamID && settlement.CustodyId != Guid.Empty)
            {
                // WP-6 stage 2 (iii-b): an order whose custody id the host cannot match is not applied. A match retires
                // the member's RefundOwed record; a timeout or a failure never reaches here.
                CraftPayerCustodyLiveSet memberCustody = CraftPayerCustodyLiveRegistry.Current;
                if (!CraftPayerMemberCustody.ResultMatches(memberCustody, settlement.CustodyId, settlement.Payer,
                        settlement.Requester, uniqueId))
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} A payer's result for uid={uniqueId} names a record this host cannot match; not applied.");
                    return;
                }
                // WP-6 stage 2 (iv-b): a retire that this host made is queued for the payer's notice. The notice goes out only
                // once a checkpoint whose snapshot was taken after this line has committed (CraftRetireNoticeBook).
                if (CraftPayerMemberCustody.RetireOnResult(memberCustody, settlement.CustodyId, settlement.Payer,
                        settlement.Requester, uniqueId, outcome, CraftSettlementCodec.ResultSettled,
                        CraftSettlementCodec.ResultAlreadySettled))
                    CraftRetireNoticeBook.Shared.Retired(settlement.Payer, settlement.CustodyId, uniqueId);
            }
            if (outcome == CraftSettlementCodec.ResultSettled || outcome == CraftSettlementCodec.ResultAlreadySettled)
            {
                settlement.State = SettlementState.Settled;
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Payer {settlement.Payer} took its materials back for uid={uniqueId} " +
                    $"(order={settlement.OrderId}, credited={credited}, overflow={overflow}, op={refundOpId})");
                bool requesterHere = requesterIsHost || (context.Online != null &&
                    context.Online.IsRemotePlayer(new CSteamID(settlement.Requester)) &&
                    remoteCraftAuthority.TryGetValue(uniqueId, out ulong owner) && owner == settlement.Requester);
                if (!requesterHere)
                {
                    // The canceller left or lost the station meanwhile: the materials are home, the job still
                    // runs with an empty record, and the next cancel goes straight to phase 2.
                    ReleaseSettlementStation(settlement.Requester, requesterIsHost, uniqueId);
                    return;
                }
                uint revision = requesterIsHost ? 0U
                    : (stationLeaseRevisions.TryGetValue(uniqueId, out uint current) ? current : 0U);
                ProceedSettlement(context, settlement, revision);
                return;
            }
            byte verdict = VerdictOfResult(outcome);
            ReleaseSettlementStation(settlement.Requester, requesterIsHost, uniqueId);
            settlements.Remove(uniqueId);
            AnswerSettlement(context, settlement.Requester, settlement.RequestId, uniqueId, verdict, 0U,
                "payer declined");
        }

        private static byte VerdictOfResult(byte result)
        {
            switch (result)
            {
                case CraftSettlementCodec.ResultNoRecord: return CraftSettlementCodec.VerdictDeclinedNoRecord;
                case CraftSettlementCodec.ResultOtherJob: return CraftSettlementCodec.VerdictDeclinedOtherJob;
                case CraftSettlementCodec.ResultBusy: return CraftSettlementCodec.VerdictDeclinedBusy;
                case CraftSettlementCodec.ResultNotLoaded: return CraftSettlementCodec.VerdictDeclinedNotLoaded;
                case CraftSettlementCodec.ResultExpired: return CraftSettlementCodec.VerdictDeclinedExpired;
                default: return CraftSettlementCodec.VerdictDeclinedFailed;
            }
        }

        // The settlement is done (or was done earlier): re-arm the station for the canceller for a full lease and
        // tell it to go on.
        private void ProceedSettlement(CraftSnapshotContext context, Settlement settlement, uint revision)
        {
            long uniqueId = settlement.UniqueId;
            float now = Time.realtimeSinceStartup;
            settlement.State = SettlementState.Settled;
            if (settlement.Requester == context.HostId.m_SteamID)
            {
                settlement.HostLeaseUntil = now + StationLeaseSeconds;
                AnswerSettlement(context, settlement.Requester, 0U, uniqueId, CraftSettlementCodec.VerdictProceed, 0U,
                    string.Empty);
                return;
            }
            remoteCraftAuthorityExpiresAt[uniqueId] = now + StationLeaseSeconds;
            AnswerSettlement(context, settlement.Requester, settlement.RequestId, uniqueId,
                CraftSettlementCodec.VerdictProceed, revision, string.Empty);
        }

        // The verdict to one canceller. A refusal is remembered for a minute so that a replayed request id gets the
        // same answer and nothing is asked twice. The host's own player is told in place.
        private void AnswerSettlement(CraftSnapshotContext context, ulong requester, uint requestId, long uniqueId,
            byte outcome, uint leaseRevision, string reason)
        {
            if (requester == context.HostId.m_SteamID)
            {
                DeliverSettleVerdict(uniqueId, 0U, outcome, leaseRevision);
                return;
            }
            if (outcome != CraftSettlementCodec.VerdictProceed) RememberVerdict(requester, requestId, uniqueId, outcome);
            SendCraftEvent(context, SubSettleVerdict, bw =>
            {
                bw.Write(requester);
                bw.Write(requestId);
                bw.Write(uniqueId);
                bw.Write(outcome);
                bw.Write(leaseRevision);
                bw.Write(reason ?? string.Empty);
            }, () => context.IsCurrent());
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Settlement verdict {outcome} to {requester} request={requestId} uid={uniqueId}" +
                (string.IsNullOrEmpty(reason) ? string.Empty : " reason=" + reason));
        }

        private void RememberVerdict(ulong requester, uint requestId, long uniqueId, byte outcome)
        {
            float now = Time.realtimeSinceStartup;
            for (int i = settleVerdictMemos.Count - 1; i >= 0; i--)
                if (now - settleVerdictMemos[i].At > SettlementReplayWindowSeconds) settleVerdictMemos.RemoveAt(i);
            RetainNewest(settleVerdictMemos, new VerdictMemo
            { Requester = requester, RequestId = requestId, UniqueId = uniqueId, Outcome = outcome, At = now });
        }

        // Appends to a settlement replay table and keeps it at the bound: the oldest entries leave first.
        internal static void RetainNewest<T>(List<T> table, T entry)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            while (table.Count >= SettlementReplayMemory) table.RemoveAt(0);
            table.Add(entry);
        }

        private bool TryAnswerFromMemo(CraftSnapshotContext context, ulong requester, uint requestId, float now)
        {
            for (int i = 0; i < settleVerdictMemos.Count; i++)
            {
                VerdictMemo memo = settleVerdictMemos[i];
                if (memo.Requester != requester || memo.RequestId != requestId ||
                    now - memo.At > SettlementReplayWindowSeconds) continue;
                AnswerSettlement(context, requester, requestId, memo.UniqueId, memo.Outcome, 0U, "repeated request");
                return true;
            }
            return false;
        }

        // A settlement lives as long as the job it settled. When the station runs another job (the payer record is
        // another object) only the settlement goes: the payer record belongs to the newer job. When the station no
        // longer runs the settled job at all, the payer record of that job goes with it.
        private void PruneSettlements()
        {
            if (settlements.Count == 0) return;
            List<long> gone = null;
            List<long> goneJobs = null;
            foreach (KeyValuePair<long, Settlement> pair in settlements)
            {
                Settlement settlement = pair.Value;
                bool sameJob = jobPayers.TryGetValue(pair.Key, out JobPayer job) && ReferenceEquals(job, settlement.Job);
                bool current = sameJob;
                if (current)
                {
                    WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(pair.Key, false);
                    current = IsSettlementJobCurrent(settlement, wgo?.components?.craft);
                }
                if (current) continue;
                if (gone == null) gone = new List<long>();
                gone.Add(pair.Key);
                if (sameJob) (goneJobs ?? (goneJobs = new List<long>())).Add(pair.Key);
            }
            if (gone == null) return;
            for (int i = 0; i < gone.Count; i++) settlements.Remove(gone[i]);
            if (goneJobs != null) for (int i = 0; i < goneJobs.Count; i++) jobPayers.Remove(goneJobs[i]);
        }

        // ── Host: the item hold (Phase A SAVECUT) ───────────────────────────────────────

        private static string HeldSettleKey(ulong requester, uint requestId) =>
            requester.ToString() + ":" + requestId.ToString();

        private void HoldSettle(CraftSnapshotContext context, ulong requester, uint requestId, CraftStateEntry identity,
            string recipeId, int amount, byte flags, ulong operationId, bool local, long uniqueId, float now)
        {
            string key = HeldSettleKey(requester, requestId);
            if (!local && heldSettleKeys.Contains(key))
            {
                heldSettleTally.Duplicate++;
                return;
            }
            PendingSettlement pending = null;
            if (local && !pendingSettlements.TryGetValue(uniqueId, out pending))
            {
                // Nothing waits for this press any more (it timed out or was answered): nothing to replay.
                heldSettleTally.Dropped++;
                return;
            }
            var held = new HeldSettle
            {
                Context = context, Sender = requester, RequestId = requestId, Identity = identity,
                RecipeId = recipeId, Amount = amount, Flags = flags, OperationId = operationId, AdmittedAt = now, Local = local,
                Pending = pending
            };
            if (!heldSettles.TryEnqueue(requester, context.Cycle, held, out SaveCutHeldRefusal _))
            {
                // The ordinary refusal: nothing is changed and the player keeps its materials.
                heldSettleTally.Refused++;
                if (local) DeliverSettleVerdict(uniqueId, 0U, CraftSettlementCodec.VerdictRate, 0U);
                else AnswerSettlement(context, requester, requestId, uniqueId, CraftSettlementCodec.VerdictRate, 0U,
                    "settlement queue full");
                return;
            }
            if (!local) heldSettleKeys.Add(key);
        }

        private void DrainHeldSettles()
        {
            heldSettles.Drain(ApplyHeldSettle, craftSnapshotCycle, StaleHeldSettle, HandBackHeldSettle,
                () => SaveCutItemHold.IsHolding);
            LogHeldSettleTally("the item hold's release");
        }

        private void ApplyHeldSettle(SaveCutHeldEntry<HeldSettle> entry)
        {
            HeldSettle held = entry.Item;
            ForgetHeldSettleKey(held);
            if (held.Local)
            {
                // The host's own press: only while its pending entry is still the one waiting. A press that timed
                // out was answered by TickPendingSettlements and is dropped here.
                if (!pendingSettlements.TryGetValue(held.Identity.UniqueId, out PendingSettlement live) ||
                    !ReferenceEquals(live, held.Pending)) return;
                heldSettleTally.Applied++;
                HostBeginSettlement(held.Context, held.Sender, 0U, held.Identity, held.RecipeId, held.Amount, held.Flags,
                    held.OperationId, replay: true);
                return;
            }
            // The live gate first: the session, the host role and the sender's membership. A sender that failed it
            // gets no frame at all, whatever the age of its entry. The target and the job are resolved by
            // HostBeginSettlement itself.
            if (!held.Context.Authorize() || !held.Context.IsCurrent() || !held.Context.Host)
            {
                heldSettleTally.Stale++;
                return;
            }
            if (held.Sender != held.Context.HostId.m_SteamID && !IsPeerPresent(held.Context, held.Sender))
            {
                heldSettleTally.Dropped++;
                return;
            }
            // Only then the deadline. A remote request the requester has probably given up on: its own pending
            // entry times out at SettlementRequestTimeoutSeconds, and a verdict after that is dropped there. Stop at
            // half of it, which leaves the transit time and the requester's clock margin.
            if (Time.realtimeSinceStartup - held.AdmittedAt > SettlementRequestTimeoutSeconds / 2f)
            {
                heldSettleTally.TimedOut++;
                AnswerSettlement(held.Context, held.Sender, held.RequestId, held.Identity.UniqueId,
                    CraftSettlementCodec.VerdictTimeout, 0U, "held too long");
                return;
            }
            heldSettleTally.Applied++;
            HostBeginSettlement(held.Context, held.Sender, held.RequestId, held.Identity, held.RecipeId,
                held.Amount, held.Flags, held.OperationId, replay: true);
        }

        // The entry belongs to another session: it is never applied. Nothing is sent, because the old session's
        // context cannot send; the requester's own timeout answers it.
        private void StaleHeldSettle(SaveCutHeldEntry<HeldSettle> entry)
        {
            ForgetHeldSettleKey(entry.Item);
            heldSettleTally.Stale++;
        }

        // A replay that threw: the ordinary refusal, so the request is answered and nothing is applied twice.
        private void HandBackHeldSettle(SaveCutHeldEntry<HeldSettle> entry, Exception fault)
        {
            HeldSettle held = entry.Item;
            ForgetHeldSettleKey(held);
            heldSettleTally.Refused++;
            if (held.Local)
                DeliverSettleVerdict(held.Identity.UniqueId, 0U, CraftSettlementCodec.VerdictRate, 0U);
            else
                AnswerSettlement(held.Context, held.Sender, held.RequestId, held.Identity.UniqueId,
                    CraftSettlementCodec.VerdictRate, 0U, "held request could not be applied");
        }

        private void ForgetHeldSettleKey(HeldSettle held)
        {
            if (!held.Local) heldSettleKeys.Remove(HeldSettleKey(held.Sender, held.RequestId));
        }

        private void LogHeldSettleTally(string when)
        {
            HeldSettleTally t = heldSettleTally;
            if (t.Applied == 0 && t.TimedOut == 0 && t.Stale == 0 && t.Refused == 0 && t.Duplicate == 0 && t.Dropped == 0)
                return;
            CoopMod.Logger.LogInfo($"{LogPrefix} Held settlement requests at {when}: applied {t.Applied}, " +
                $"timed out {t.TimedOut}, stale {t.Stale}, refused {t.Refused}, duplicate {t.Duplicate}, " +
                $"dropped {t.Dropped}.");
            t.Applied = t.TimedOut = t.Stale = t.Refused = t.Duplicate = t.Dropped = 0;
        }

        /// <summary>
        /// The ask preparer of the craft lane: a member who is the requester or the payer of a settlement whose
        /// order is out (its materials may still leave the payer, or its station grant may still apply) is not
        /// asked now. Nothing is changed here. The refusal says <see cref="SaveAskBlock.CraftSettling"/>.
        /// </summary>
        private bool PrepareSettleAsk(ulong memberSteamId, out string refusal, out SaveAskBlock block)
        {
            refusal = null;
            block = SaveAskBlock.None;
            foreach (KeyValuePair<long, Settlement> pair in settlements)
            {
                if (pair.Value.State != SettlementState.Asking) continue;
                if (pair.Value.Requester != memberSteamId && pair.Value.Payer != memberSteamId) continue;
                refusal = "a craft settlement is in flight";
                block = SaveAskBlock.CraftSettling;
                return false;
            }
            return true;
        }

        // ── Host: timers ────────────────────────────────────────────────────────────

        /// <summary>
        /// Host: retry an order once, time a silent payer out, and let go of a station held for the host's own
        /// player whose action never ran. Requester: give up on a request nobody answered. Ready frames only.
        /// </summary>
        private void TickSettlements()
        {
            float now = Time.realtimeSinceStartup;
            if (IsHost && settlements.Count > 0) TickHostSettlements(now);
            if (IsHost) TickAwayRestores(now);
            if (IsHost) DrainRetireNotices();
            if (pendingSettlements.Count > 0) TickPendingSettlements(now);
            if (heldSettles.HasPending && !SaveCutItemHold.IsHolding) DrainHeldSettles();
            if (settlementRetryAt.Count > 0)
            {
                List<long> due = null;
                foreach (KeyValuePair<long, float> pair in settlementRetryAt)
                    if (now >= pair.Value) (due ?? (due = new List<long>())).Add(pair.Key);
                if (due != null) for (int i = 0; i < due.Count; i++) settlementRetryAt.Remove(due[i]);
            }
        }

        private void TickHostSettlements(float now)
        {
            List<Settlement> snapshot = new List<Settlement>(settlements.Values);
            for (int i = 0; i < snapshot.Count; i++)
            {
                Settlement settlement = snapshot[i];
                if (!settlements.TryGetValue(settlement.UniqueId, out Settlement live) || !ReferenceEquals(live, settlement))
                    continue;
                if (!TryCaptureCraftSessionContext(CSteamID.Nil, out CraftSnapshotContext context, authenticate: false) ||
                    !context.Host) continue;
                bool requesterIsHost = settlement.Requester == context.HostId.m_SteamID;
                if (!requesterIsHost && !IsPeerPresent(context, settlement.Requester))
                {
                    // The canceller left. Its hold on the station ends; a payer that already took its materials back
                    // leaves the settlement done, so the next cancel goes straight to phase 2.
                    ReleaseSettlementStation(settlement.Requester, false, settlement.UniqueId);
                    if (settlement.State == SettlementState.Settled) continue;
                }
                if (settlement.State == SettlementState.Asking && settlement.Payer != context.HostId.m_SteamID &&
                    !IsPeerPresent(context, settlement.Payer))
                {
                    ReleaseSettlementStation(settlement.Requester, requesterIsHost, settlement.UniqueId);
                    settlements.Remove(settlement.UniqueId);
                    AnswerSettlement(context, settlement.Requester, settlement.RequestId, settlement.UniqueId,
                        CraftSettlementCodec.VerdictPayerAway, 0U, "payer left");
                    continue;
                }
                if (settlement.State == SettlementState.Asking)
                {
                    float age = now - settlement.OrderedAt;
                    if (age >= SettlementOrderLifetimeSeconds)
                    {
                        // Nobody answered: nothing was credited that the host knows of. A payer that did credit
                        // answers a later cancel from its replay memory, so this cannot lose the materials.
                        ReleaseSettlementStation(settlement.Requester, requesterIsHost, settlement.UniqueId);
                        settlements.Remove(settlement.UniqueId);
                        AnswerSettlement(context, settlement.Requester, settlement.RequestId, settlement.UniqueId,
                            CraftSettlementCodec.VerdictTimeout, 0U, "payer silent");
                    }
                    else if (!settlement.Retried && age >= SettlementOrderRetrySeconds &&
                        settlement.Payer != context.HostId.m_SteamID)
                    {
                        settlement.Retried = true;
                        SendSettleOrder(context, settlement);
                    }
                    continue;
                }
                // Settled: a station held for the host's own player is let go when its action never ran.
                if (requesterIsHost && settlement.HostLeaseUntil > 0f && now >= settlement.HostLeaseUntil)
                {
                    settlement.HostLeaseUntil = 0f;
                    ReleaseSettlementStation(settlement.Requester, true, settlement.UniqueId);
                }
            }
        }

        private static bool IsPeerPresent(CraftSnapshotContext context, ulong steamId) =>
            context.Online != null && context.Online.IsRemotePlayer(new CSteamID(steamId));

        private void TickPendingSettlements(float now)
        {
            List<long> late = null;
            foreach (KeyValuePair<long, PendingSettlement> pair in pendingSettlements)
                if (now - pair.Value.SentAt >= SettlementRequestTimeoutSeconds)
                    (late ?? (late = new List<long>())).Add(pair.Key);
            if (late == null) return;
            for (int i = 0; i < late.Count; i++)
            {
                long uniqueId = late[i];
                if (!pendingSettlements.TryGetValue(uniqueId, out PendingSettlement pending)) continue;
                pendingSettlements.Remove(uniqueId);
                settlementRetryAt[uniqueId] = now + SettlementRetryDelaySeconds;
                if (pending.Target != null && pending.Target.IsCurrent())
                    ShowSettlementVerdict(CraftSettlementCodec.VerdictTimeout);
            }
        }

        // ── Requester: the verdict ──────────────────────────────────────────────────

        private void HandleSettleVerdict(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)
        {
            ulong targetSteamId = reader.ReadUInt64();
            uint requestId = reader.ReadUInt32();
            long uniqueId = reader.ReadInt64();
            byte outcome = reader.ReadByte();
            uint revision = reader.ReadUInt32();
            string reason = BoundedBinaryReads.ReadString(reader);

            if (context.Host || !context.Authorize() || targetSteamId != context.Session.LocalActorSteamId) return;
            if (!pendingSettlements.TryGetValue(uniqueId, out PendingSettlement pending) ||
                pending.RequestId != requestId || pending.Target == null || !pending.Target.IsCurrent())
                return;
            if (outcome == CraftSettlementCodec.VerdictProceed && (revision == 0U || revision == uint.MaxValue)) return;
            pendingSettlements.Remove(uniqueId);
            if (outcome != CraftSettlementCodec.VerdictProceed)
            {
                settlementRetryAt[uniqueId] = Time.realtimeSinceStartup + SettlementRetryDelaySeconds;
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Settlement for uid={uniqueId} refused: outcome={outcome} reason={reason}");
                ShowSettlementVerdict(outcome);
                return;
            }
            // Install the lease exactly as a granted lease decision does, remember it as the settlement's, and
            // queue the player's action for the next frame, where a cancel can send its state before its release.
            ClientLease lease = InstallGrantedClientLease(uniqueId, revision);
            if (settlementGrants.Count >= MaxSettlementGrants && !settlementGrants.ContainsKey(uniqueId))
                settlementGrants.Clear();
            settlementGrants[uniqueId] = new SettlementGrant
            { Lease = lease, Revision = revision, RecipeId = pending.RecipeId, Amount = pending.Amount };
            ShowSettlementVerdict(outcome);
            DeferStationAction(pending.Craft, pending.Resume, pending.Target);
        }

        // The host's own player is told in place, through the same verdict code.
        private void DeliverSettleVerdict(long uniqueId, uint requestId, byte outcome, uint revision)
        {
            if (!pendingSettlements.TryGetValue(uniqueId, out PendingSettlement pending) || pending.Target == null ||
                !pending.Target.IsCurrent()) return;
            pendingSettlements.Remove(uniqueId);
            if (outcome != CraftSettlementCodec.VerdictProceed)
            {
                settlementRetryAt[uniqueId] = Time.realtimeSinceStartup + SettlementRetryDelaySeconds;
                ShowSettlementVerdict(outcome);
                return;
            }
            ShowSettlementVerdict(outcome);
            if (hostSettledActions.Count < MaxDeferredStationActions)
                hostSettledActions.Add(new HostSettledAction
                { Craft = pending.Craft, Target = pending.Target, Action = pending.Resume });
        }

        private void RunHostSettledActions()
        {
            if (hostSettledActions.Count == 0 || !IsStateReceiverReady || flushingCraftWorkReleases ||
                handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot || maintainingCraftSnapshot ||
                dispatchingCraftSnapshot || isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion ||
                GlobalRemoteApplyActive)
                return;
            HostSettledAction[] actions = hostSettledActions.ToArray();
            hostSettledActions.Clear();
            for (int i = 0; i < actions.Length; i++)
            {
                HostSettledAction pending = actions[i];
                if (!IsHost || pending.Target == null || !pending.Target.IsCurrent() ||
                    !HoldsSettlementLease(pending.Craft)) continue;
                try { pending.Action(); }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} A settled station action failed: {ex.Message}");
                    if (pending.Target.IsCurrent()) ReleaseUnusedStationLease(pending.Craft);
                }
            }
        }

        // The line for one verdict. Each is the reply to a press, so none is throttled.
        private void ShowSettlementVerdict(byte outcome)
        {
            switch (outcome)
            {
                case CraftSettlementCodec.VerdictProceed:
                    ShowSettlementNotice(SettleDoneLine);
                    break;
                case CraftSettlementCodec.VerdictPayerAway:
                    ShowStationRefusal(ForeignCancelAwayLine, ForeignCancelBubble);
                    break;
                case CraftSettlementCodec.VerdictPayerIsRequester:
                    ShowStationRefusal(SettleOwnRecordGoneLine, ForeignCancelBubble);
                    break;
                case CraftSettlementCodec.VerdictDeclinedNoRecord:
                    ShowStationRefusal(SettleNoRecordLine, ForeignCancelBubble);
                    break;
                case CraftSettlementCodec.VerdictDeclinedOtherJob:
                    ShowStationRefusal(SettleOtherJobLine, "Try again");
                    break;
                case CraftSettlementCodec.VerdictDeclinedBusy:
                case CraftSettlementCodec.VerdictDeclinedNotLoaded:
                case CraftSettlementCodec.VerdictDeclinedExpired:
                case CraftSettlementCodec.VerdictDeclinedFailed:
                    ShowStationRefusal(SettleBusyLine, "Try again");
                    break;
                case CraftSettlementCodec.VerdictInUse:
                    ShowStationRefusal("That workstation is already in use by another player.", "In use");
                    break;
                case CraftSettlementCodec.VerdictStateChanged:
                    ShowStationRefusal("That workstation just changed. Try again.", "Just changed");
                    break;
                case CraftSettlementCodec.VerdictTimeout:
                    ShowStationRefusal(SettleNoAnswerLine, "No answer");
                    break;
                case CraftSettlementCodec.VerdictRate:
                    ShowStationRefusal(SettleTooManyLine, "Wait a moment");
                    break;
                default:
                    ShowStationRefusal(ForeignCancelLine, ForeignCancelBubble);
                    break;
            }
        }

        // A line in the chat without the red bubble.
        private void ShowSettlementNotice(string chatLine)
        {
            try { GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + chatLine); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug($"{LogPrefix} The settlement chat line could not be shown: {ex.Message}");
            }
        }

        // ── Payer: the order ────────────────────────────────────────────────────────

        private void HandleSettleOrder(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)
        {
            ulong targetSteamId = reader.ReadUInt64();
            uint orderId = reader.ReadUInt32();
            long uniqueId = reader.ReadInt64();
            string objId = BoundedBinaryReads.ReadString(reader);
            string customTag = BoundedBinaryReads.ReadString(reader);
            var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            string craftId = BoundedBinaryReads.ReadString(reader);
            int amount = reader.ReadInt32();
            uint leaseRevision = reader.ReadUInt32();
            ulong requester = reader.ReadUInt64();
            byte flags = reader.ReadByte();
            ulong operationId = reader.ReadUInt64();
            Guid custodyId = CraftSettlementCodec.ReadOrderCustodyId(reader);

            // Only the authenticated host's order that names this game as the payer is queued.
            if (context.Host || !context.Authorize() || targetSteamId != context.Session.LocalActorSteamId) return;
            for (int i = 0; i < settleOrders.Count; i++)
                if (settleOrders[i].OrderId == orderId) return;
            var job = new SettleOrderJob
            {
                OrderId = orderId, RecipeId = craftId, Amount = amount, LeaseRevision = leaseRevision,
                CustodyId = custodyId, Requester = requester, Flags = flags, ReceivedAt = Time.realtimeSinceStartup, Session = context.Session,
                OperationId = operationId,
                Station = new CraftStateEntry
                {
                    UniqueId = uniqueId, ObjId = objId, CustomTag = customTag,
                    PosX = position.x, PosY = position.y, PosZ = position.z
                }
            };
            if (settleOrders.Count >= MaxQueuedSettleOrders)
            {
                SendSettleResult(context, job, new SettleExecution { Outcome = CraftSettlementCodec.ResultBusy });
                return;
            }
            // Phase B STORY-03 (B5): an order that names another operation than the one this game's own start was bound to is
            // for another job. This game answers it as another job, and settles nothing.
            ulong knownOperation = JobOperationOf(uniqueId, craftId);
            if (operationId != 0UL && knownOperation != 0UL && knownOperation != operationId)
            {
                SendSettleResult(context, job, new SettleExecution { Outcome = CraftSettlementCodec.ResultOtherJob });
                return;
            }
            settleOrders.Add(job);
        }

        // WP-6 stage 2 (iv): the restore order is the order with the record's documents, for exactly this custody id, payer,
        // canceller and station. A record that does not match, or a document shape outside the claim tail's bounds, sends nothing.
        private bool TrySendRestoreOrder(CraftSnapshotContext context, Settlement settlement)
        {
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || !custody.TryGet(settlement.CustodyId, out CraftPayerCustodyRecord record) ||
                record.State != CraftPayerCustodyState.RefundOwed || record.Payer != settlement.Payer ||
                record.Canceller != settlement.Requester || record.StationUniqueId != settlement.UniqueId) return false;
            var documents = new List<byte[]>(record.DocumentCount);
            for (int i = 0; i < record.DocumentCount; i++) documents.Add(record.GetDocument(i));
            using (var probe = new MemoryStream())
            using (var probeWriter = new BinaryWriter(probe))
            {
                if (!CraftSettlementCodec.TryWriteRestoreTail(probeWriter, record.DurabilityIndex, record.DurabilityCredit,
                        documents)) return false;
            }
            bool sent = SendCraftEvent(context, SubSettleRestore, bw =>
            {
                bw.Write(settlement.Payer);
                bw.Write(settlement.OrderId);
                WriteSettlementStation(bw, settlement.Station);
                bw.Write(settlement.RecipeId);
                bw.Write(settlement.Amount);
                bw.Write(settlement.Job.StartLeaseRevision);
                bw.Write(settlement.Requester);
                bw.Write(settlement.Flags);
                bw.Write(settlement.Job.OperationId);
                CraftSettlementCodec.WriteOrderCustodyId(bw, settlement.CustodyId);
                CraftSettlementCodec.TryWriteRestoreTail(bw, record.DurabilityIndex, record.DurabilityCredit, documents);
            }, () => context.IsCurrent());
            if (sent) settlement.RestoreSent = true;
            return sent;
        }

        // The payer's side of the restore order. Only the authenticated host's order that names this game, with a custody id and
        // a document shape inside the bounds, is queued. Any other shape changes nothing.
        private void HandleSettleRestore(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)
        {
            ulong targetSteamId = reader.ReadUInt64();
            uint orderId = reader.ReadUInt32();
            long uniqueId = reader.ReadInt64();
            string objId = BoundedBinaryReads.ReadString(reader);
            string customTag = BoundedBinaryReads.ReadString(reader);
            var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            string craftId = BoundedBinaryReads.ReadString(reader);
            int amount = reader.ReadInt32();
            uint leaseRevision = reader.ReadUInt32();
            ulong requester = reader.ReadUInt64();
            byte flags = reader.ReadByte();
            ulong operationId = reader.ReadUInt64();
            Guid custodyId = CraftSettlementCodec.ReadOrderCustodyId(reader);
            byte durabilityIndex;
            int durabilityCredit;
            List<byte[]> documents;
            try { CraftSettlementCodec.ReadRestoreTail(reader, out durabilityIndex, out durabilityCredit, out documents); }
            catch (Exception) { return; }
            if (reader.BaseStream.Position != reader.BaseStream.Length || custodyId == Guid.Empty) return;
            if (context.Host || !context.Authorize() || senderID.m_SteamID != context.HostId.m_SteamID ||
                targetSteamId != context.Session.LocalActorSteamId) return;
            for (int i = 0; i < settleOrders.Count; i++)
                if (settleOrders[i].OrderId == orderId) return;
            var job = new SettleOrderJob
            {
                OrderId = orderId, RecipeId = craftId, Amount = amount, LeaseRevision = leaseRevision,
                CustodyId = custodyId, Requester = requester, Flags = flags, ReceivedAt = Time.realtimeSinceStartup,
                OperationId = operationId, Session = context.Session, Restore = true, DurabilityIndex = durabilityIndex,
                DurabilityCredit = durabilityCredit, RestoreDocuments = documents,
                Station = new CraftStateEntry
                {
                    UniqueId = uniqueId, ObjId = objId, CustomTag = customTag,
                    PosX = position.x, PosY = position.y, PosZ = position.z
                }
            };
            if (settleOrders.Count >= MaxQueuedSettleOrders)
            {
                SendSettleResult(context, job, new SettleExecution { Outcome = CraftSettlementCodec.ResultBusy });
                return;
            }
            settleOrders.Add(job);
        }

        // WP-6 stage 2 (iv): the host's retire notice prunes the id from this payer's live marker. The gate accepts only the
        // authenticated host, for this payer, in the current session. A notice for an id this game does not hold changes nothing.
        private void HandleSettleRetire(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)
        {
            ulong target = reader.ReadUInt64();
            long uniqueId = reader.ReadInt64();
            Guid custodyId = CraftSettlementCodec.ReadOrderCustodyId(reader);
            if (reader.BaseStream.Position != reader.BaseStream.Length || uniqueId <= 0L || context.Host) return;
            ulong localSteamId = context.Session != null ? context.Session.LocalActorSteamId : 0UL;
            bool current = context.IsCurrent() && context.Authorize();
            if (!CraftRetireNoticeGate.Accept(senderID.m_SteamID == context.HostId.m_SteamID, target, localSteamId,
                    current, custodyId)) return;
            if (LocalPayerCreditMarkerStore.Local.Retire(localSteamId, custodyId) == PayerCreditPruneResult.Pruned)
                CoopMod.Logger.LogInfo($"{LogPrefix} The host retired a record of uid={uniqueId}; its payer credit id is pruned.");
        }

        private void QueueSettleOrder(SettleOrderJob job)
        {
            if (settleOrders.Count < MaxQueuedSettleOrders) settleOrders.Add(job);
        }

        private bool SendSettleResult(CraftSnapshotContext context, SettleOrderJob job, SettleExecution result)
        {
            return SendCraftEvent(context, SubSettleResult, bw =>
            {
                bw.Write(job.OrderId);
                bw.Write(job.Station.UniqueId);
                bw.Write(job.LeaseRevision);
                bw.Write(result.Outcome);
                bw.Write((byte)Math.Min(result.Credited, CraftSettlementCodec.MaxCredited));
                bw.Write(result.Overflow);
                bw.Write(result.RefundOpId);
                // Phase B STORY-03 (B5): the result echoes the operation of the order it answers, a cancel's included.
                bw.Write(job.OperationId);
            }, () => context.IsCurrent());
        }

        /// <summary>
        /// Run the queued orders on a ready frame, in order. The payer holds no lease and publishes no station
        /// state, so an order is one synchronous step: prove, credit, consume, answer.
        /// </summary>
        private void RunSettleOrders()
        {
            if (settleOrders.Count == 0 || !IsStateReceiverReady || flushingCraftWorkReleases ||
                handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot || maintainingCraftSnapshot ||
                dispatchingCraftSnapshot || isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion ||
                GlobalRemoteApplyActive)
                return;
            SettleOrderJob[] jobs = settleOrders.ToArray();
            settleOrders.Clear();
            for (int i = 0; i < jobs.Length; i++)
            {
                SettleOrderJob job = jobs[i];
                if (!TryCaptureCraftSessionContext(CSteamID.Nil, out CraftSnapshotContext context, authenticate: false) ||
                    !ReferenceEquals(context.Session, job.Session)) continue;
                SettleExecution result = ExecuteSettleOrder(job);
                if (job.Local)
                {
                    if (settlements.TryGetValue(job.Station.UniqueId, out Settlement settlement) &&
                        settlement.State == SettlementState.Asking && settlement.OrderId == job.OrderId)
                        ApplySettleResult(context, settlement, result.Outcome, result.Credited, result.Overflow,
                            result.RefundOpId);
                    continue;
                }
                SendSettleResult(context, job, result);
            }
        }

        /// <summary>
        /// Prove this game ran the job the order names and credit its own record to its own character, once. The
        /// credit comes first and the consumption second, so a failure in between can only duplicate.
        /// </summary>
        private SettleExecution ExecuteSettleOrder(SettleOrderJob job)
        {
            var result = new SettleExecution();
            try
            {
                if (job?.Station == null || job.Session == null)
                { result.Outcome = CraftSettlementCodec.ResultExpired; return result; }
                if (!TryCaptureCraftSessionContext(CSteamID.Nil, out CraftSnapshotContext context, authenticate: false) ||
                    !ReferenceEquals(context.Session, job.Session) ||
                    context.Session.LocalActorSteamId != job.Session.LocalActorSteamId ||
                    !context.IsCurrent() || !context.Authorize(outgoing: true) || !context.IsCurrent())
                { result.Outcome = CraftSettlementCodec.ResultBusy; return result; }

                // A replayed order is answered from what was done, and nothing is credited twice.
                for (int i = 0; i < appliedSettleOrders.Count; i++)
                {
                    AppliedSettleOrder done = appliedSettleOrders[i];
                    if (!MatchesAppliedSettlement(done, job)) continue;
                    result.Outcome = CraftSettlementCodec.ResultAlreadySettled;
                    result.Credited = done.Credited; result.Overflow = done.Overflow;
                    result.RefundOpId = done.RefundOpId;
                    return result;
                }
                // WP-6 stage 2 (iv): an id pruned after the host's retire is answered as settled, with no credit.
                if (job.CustodyId != Guid.Empty &&
                    LocalPayerCreditMarkerStore.Local.IsPruned(context.Session.LocalActorSteamId, job.CustodyId))
                { result.Outcome = CraftSettlementCodec.ResultAlreadySettled; return result; }
                if (Time.realtimeSinceStartup - job.ReceivedAt > SettlementOrderLifetimeSeconds)
                { result.Outcome = CraftSettlementCodec.ResultExpired; return result; }
                if (!context.IsCurrent() || IsLocalGameBusyForSettlement() || !context.IsCurrent())
                { result.Outcome = CraftSettlementCodec.ResultBusy; return result; }

                WorldGameObject station = ResolveWGO(job.Station, context.IsCurrent,
                    context.Sequences?.AcceptedStationTargets);
                if (!context.IsCurrent() || station == null || station.is_removed ||
                    station.unique_id != job.Station.UniqueId || station.obj_id != job.Station.ObjId ||
                    station.custom_tag != job.Station.CustomTag ||
                    !station.transform.position.x.Equals(job.Station.PosX) ||
                    !station.transform.position.y.Equals(job.Station.PosY) ||
                    !station.transform.position.z.Equals(job.Station.PosZ))
                { result.Outcome = CraftSettlementCodec.ResultNotLoaded; return result; }
                CraftComponent craft = station.components?.craft;
                if (!context.IsCurrent() || craft == null)
                { result.Outcome = CraftSettlementCodec.ResultNotLoaded; return result; }
                if (context.Player == null)
                { result.Outcome = CraftSettlementCodec.ResultBusy; return result; }
                if (!CraftEventTarget.TryCapture(context, station, craft, out CraftEventTarget target) ||
                    !context.IsCurrent() || !target.IsCurrent())
                { result.Outcome = CraftSettlementCodec.ResultNotLoaded; return result; }

                if (!startedHere.TryGetValue(job.Station.UniqueId, out StartedJob started))
                {
                    if (job.Local && CreditRestoredHostCustody(job, station, craft, context, target, result)) return result;
                    if (job.Restore) { CreditRestoredDocuments(job, station, craft, context, result); return result; }
                    result.Outcome = CraftSettlementCodec.ResultNoRecord;
                    return result;
                }
                // P2B-S3: this game's own native cancel already dropped the materials of this very start at the station. No
                // regular order for it may pay them again: it is answered as settled, nothing is credited and no marker is
                // written. A restore order is not answered here: it names the host's current station revision, not the start's,
                // and carries the documents of a job that may be an older one this game still owes; it falls to the branches
                // below, which credit its own documents once on the payer's marker.
                if (!job.Restore && started.RefundedByOwnCancel && started.RecipeId == job.RecipeId &&
                    started.LeaseRevision == job.LeaseRevision)
                { result.Outcome = CraftSettlementCodec.ResultAlreadySettled; return result; }
                // Note DV: a restore order for a started job whose craft has ended (another player cancelled it while this payer
                // was away) credits the host's copy once, through CreditEndedRestore and the payer's marker.
                if (job.Restore && !craft.is_crafting && started.RecipeId == job.RecipeId)
                {
                    CreditEndedRestore(job, station, craft, context, started, result);
                    return result;
                }
                if (started.RecipeId != job.RecipeId || started.LeaseRevision != job.LeaseRevision ||
                    !craft.is_crafting || craft.current_craft == null || craft.current_craft.id != job.RecipeId ||
                    craft.craft_amount != job.Amount)
                { result.Outcome = CraftSettlementCodec.ResultOtherJob; return result; }
                var used = StartUsedItemsField?.GetValue(craft) as List<Item>;
                var durability = StartDurabilityItemField?.GetValue(craft) as Item;
                if (used == null || !ReferenceEquals(used, started.Used) || used.Count == 0)
                {
                    // WP-6 stage 2 (R4): the payer's own list was replaced. Only a restore order may credit the host's copy of the
                    // start; any other order keeps the refusal.
                    if (job.Restore) CreditReplacedRecord(job, station, craft, context, started, result);
                    else result.Outcome = CraftSettlementCodec.ResultNoRecord;
                    return result;
                }

                var proof = new SettlementCreditProof
                {
                    Receiver = this, Job = job, Context = context, Target = target,
                    Station = station, Player = context.Player, Craft = craft,
                    Recipe = craft.current_craft, Started = started, Used = used,
                    UsedItems = used.ToArray(),
                    Durability = durability, PayerSteamId = context.Session.LocalActorSteamId
                };
                if (!proof.IsCreditCurrent())
                { result.Outcome = CraftSettlementCodec.ResultOtherJob; return result; }

                // WP-6 stage 2 (iii-a): the live marker decides before any credit. A held id is consumed without a credit;
                // at the cap, or with no marker bound for this game, nothing is credited. Zero keeps today's credit.
                var payerMarkers = LocalPayerCreditMarkerStore.Local;
                PayerCreditDecision payerDecision = payerMarkers.Decide(context.Session.LocalActorSteamId, job.CustodyId);
                if (payerDecision == PayerCreditDecision.AlreadyCredited)
                {
                    ConsumeHeldWithoutCredit(job, craft, started, proof, result);
                    return result;
                }
                if (payerDecision == PayerCreditDecision.NoMarker && job.CustodyId != Guid.Empty &&
                    payerMarkers.TakeUnboundDecisionWarning())
                    CoopMod.Logger.LogWarning($"{LogPrefix} No payer marker is loaded for this game: the nonzero order " +
                        $"for {job.RecipeId} takes today's credit with no duplicate protection.");
                if (payerDecision == PayerCreditDecision.Unbound || payerDecision == PayerCreditDecision.AtCap)
                {
                    if (payerDecision == PayerCreditDecision.AtCap && payerMarkers.TakeCapWarning())
                        CoopMod.Logger.LogWarning($"{LogPrefix} The payer credit marker is full ({PayerCreditMarker.MaximumIds} ids); " +
                            "no refund is credited until a later sub-slice prunes it.");
                    result.Outcome = CraftSettlementCodec.ResultFailed;
                    return result;
                }
                CreditPayerRecord(job, station, craft, context.Player, used, started, proof, result);
                // The credit, this id and the consume above are one synchronous step. A refused add after a credit can
                // only duplicate, and it is logged.
                if (result.Outcome == CraftSettlementCodec.ResultSettled && payerDecision == PayerCreditDecision.Credit &&
                    !payerMarkers.TryRecordCredit(context.Session.LocalActorSteamId, job.CustodyId, payerDecision, out PayerCreditMarkerFailure markFailure))
                    CoopMod.Logger.LogWarning($"{LogPrefix} The credit of {job.RecipeId} was not recorded in the payer marker ({markFailure}).");
                if (result.Outcome == CraftSettlementCodec.ResultSettled)
                {
                    // The record is consumed and the materials are with the payer. A context change after that point
                    // must not turn the credit into a failure: a Failed answer would leave the host's RefundOwed record
                    // unretired, and a later order could credit the same materials again.
                    RetainNewest(appliedSettleOrders, new AppliedSettleOrder
                    {
                        OrderId = job.OrderId, UniqueId = job.Station.UniqueId, LeaseRevision = job.LeaseRevision,
                        OperationId = job.OperationId,
                        Session = job.Session, PayerSteamId = job.Session.LocalActorSteamId,
                        Station = CloneSettlementStation(job.Station), RecipeId = job.RecipeId, Amount = job.Amount,
                        Credited = result.Credited, Overflow = result.Overflow, RefundOpId = result.RefundOpId
                    });
                    // The credit above and this retire belong to one decision body: nothing runs between them.
                    RetireHostCustodyAfterCredit(job);
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} A settlement order failed before it changed anything: {ex.GetType().Name}");
                result.Outcome = CraftSettlementCodec.ResultFailed;
            }
            return result;
        }

        // A new host order may arrive after the original result and its one retry
        // were both lost. The old order ID is then gone at the host, but the payer
        // has already consumed its start record. Reconcile against the exact
        // session, local payer, station and started job retained with the refund;
        // never infer identity from a recipe name alone. The bounded replay table
        // is cleared with the session and keeps only the most recent 64 refunds.
        private static bool MatchesAppliedSettlement(AppliedSettleOrder applied, SettleOrderJob job)
        {
            if (applied == null || job == null || job.Session == null || job.Station == null ||
                !ReferenceEquals(applied.Session, job.Session) ||
                applied.PayerSteamId != job.Session.LocalActorSteamId ||
                applied.UniqueId != job.Station.UniqueId || applied.LeaseRevision != job.LeaseRevision ||
                applied.RecipeId != job.RecipeId || applied.Amount != job.Amount || applied.OperationId != job.OperationId ||
                applied.Station == null)
                return false;
            CraftStateEntry left = applied.Station;
            CraftStateEntry right = job.Station;
            return left.UniqueId == right.UniqueId && left.ObjId == right.ObjId &&
                left.CustomTag == right.CustomTag && left.PosX == right.PosX &&
                left.PosY == right.PosY && left.PosZ == right.PosZ;
        }

        private static CraftStateEntry CloneSettlementStation(CraftStateEntry station) => station == null ? null :
            new CraftStateEntry
            {
                UniqueId = station.UniqueId, ObjId = station.ObjId, CustomTag = station.CustomTag,
                PosX = station.PosX, PosY = station.PosY, PosZ = station.PosZ
            };

        // The game's own order of return (MixedCraftGUI.ReturnItemsToInventory): the character's inventory, then the
        // storage near the station, then dropped at the station. The record is consumed only after the credit.
        private void CreditPayerRecord(SettleOrderJob job, WorldGameObject station, CraftComponent craft,
            WorldGameObject player, List<Item> used, StartedJob started, SettlementCreditProof proof,
            SettleExecution result)
        {
            CraftDefinition recipe = proof.Recipe;
            Item durability = proof.Durability;
            // The durability the start charged is part of what the game's cancel gives back.
            bool gaveDurability = recipe.takes_item_durability && durability != null;
            NativeProducerScope scope = null;
            try
            {
                if (!proof.IsCreditCurrent())
                { result.Outcome = CraftSettlementCodec.ResultFailed; return; }
                scope = BeginNativePayerCreditAttribution(recipe.id, used, station, started,
                    job.LeaseRevision, proof.PayerSteamId);
            }
            catch (Exception) { scope = null; }
            bool credited = false;
            bool staleAfterNativeCallback = false;
            try
            {
                if (!proof.IsCreditCurrent())
                { result.Outcome = CraftSettlementCodec.ResultFailed; return; }
                if (gaveDurability) durability.durability += recipe.dur_needs_item;
                if (!proof.IsCreditCurrent())
                { result.Outcome = CraftSettlementCodec.ResultFailed; return; }
                CreditInsertion inserted = PutCreditedItems(used, station, player, result, proof.IsCreditCurrent);
                if (inserted == CreditInsertion.NotCurrent)
                { result.Outcome = CraftSettlementCodec.ResultFailed; return; }
                if (inserted == CreditInsertion.StaleAfterNativeCallback)
                {
                    staleAfterNativeCallback = true;
                    result.Outcome = CraftSettlementCodec.ResultFailed;
                    return;
                }
                credited = true;
            }
            catch (Exception ex)
            {
                // The record stays whole: what already reached the inventory is a duplicate if the cancel is asked
                // again, never a loss.
                if (gaveDurability && proof.IsCreditCurrent()) durability.durability -= recipe.dur_needs_item;
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Taking back the materials of {recipe.id} on {station.obj_id} failed: {ex.GetType().Name}");
                result.Outcome = CraftSettlementCodec.ResultFailed;
            }
            finally
            {
                try
                {
                    if (scope != null)
                    {
                        result.RefundOpId = scope.Operation.OperationId;
                        scope.Close(credited ? NativeProducerOutcome.Completed : NativeProducerOutcome.Aborted);
                    }
                }
                catch (Exception) { }
            }
            if (!credited || staleAfterNativeCallback || !proof.IsCreditCurrent())
            {
                if (result.Outcome == 0) result.Outcome = CraftSettlementCodec.ResultFailed;
                return;
            }

            // Consume second, so that only a failure before this point can duplicate.
            var emptyUsed = new List<Item>();
            if (!proof.IsCreditCurrent())
            { result.Outcome = CraftSettlementCodec.ResultFailed; return; }
            StartUsedItemsField.SetValue(craft, emptyUsed);
            if (!proof.IsAfterUsedClearCurrent(emptyUsed) ||
                !startedHere.TryGetValue(job.Station.UniqueId, out StartedJob currentStarted) ||
                !ReferenceEquals(currentStarted, started))
            { result.Outcome = CraftSettlementCodec.ResultFailed; return; }
            startedHere.Remove(job.Station.UniqueId);
            result.Outcome = CraftSettlementCodec.ResultSettled;

            // The refund of the points a gratitude entry's delete returns belongs to the payer's game as well.
            if ((job.Flags & CraftSettlementCodec.FlagReturnsGratitude) != 0 &&
                proof.IsContextTargetCurrent() && station.is_current_craft_gratitude)
            {
                try
                {
                    if (proof.IsContextTargetCurrent()) craft.ReturnPlayerGratitudePoints();
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} Returning the gratitude points failed: {ex.GetType().Name}");
                }
            }
            if (proof.IsContextTargetCurrent())
            {
                try { InventorySync.Instance?.NotifyInventoryMutated(player, force: true); }
                catch (Exception) { }
            }
            if (proof.IsContextTargetCurrent()) ShowSettlementNotice(PayerNotice(job.Requester, result.Overflow));
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Took back {result.Credited} stack(s) of {recipe.id} on {station.obj_id} for this " +
                $"character at {job.Requester}'s cancel (overflow={result.Overflow}, op={result.RefundOpId})");
        }

        // WP-6 stage 2 (iii-a): the order's id is already credited (the marker holds it). The native list is consumed
        // without a credit, the way CreditPayerRecord consumes it, and the job is answered AlreadySettled.
        private void ConsumeHeldWithoutCredit(SettleOrderJob job, CraftComponent craft, StartedJob started,
            SettlementCreditProof proof, SettleExecution result)
        {
            var emptyUsed = new List<Item>();
            if (!proof.IsCreditCurrent())
            { result.Outcome = CraftSettlementCodec.ResultFailed; return; }
            StartUsedItemsField.SetValue(craft, emptyUsed);
            if (!proof.IsAfterUsedClearCurrent(emptyUsed) ||
                !startedHere.TryGetValue(job.Station.UniqueId, out StartedJob currentStarted) ||
                !ReferenceEquals(currentStarted, started))
            { result.Outcome = CraftSettlementCodec.ResultFailed; return; }
            startedHere.Remove(job.Station.UniqueId);
            result.Outcome = CraftSettlementCodec.ResultAlreadySettled;
        }

        private static int TotalValue(List<Item> items)
        {
            int total = 0;
            for (int i = 0; i < items.Count; i++) if (items[i] != null) total += items[i].value;
            return total;
        }

        private static string PayerNotice(ulong requester, byte overflow)
        {
            string line = SettlementDisplayName(requester) + " cancelled your craft at the workstation. Your materials are back.";
            if (overflow == CraftSettlementCodec.OverflowStorage)
                return line + " Some did not fit in your inventory and went to storage nearby.";
            if (overflow == CraftSettlementCodec.OverflowDropped)
                return line + " Some did not fit in your inventory and were dropped at the workstation.";
            if (overflow == CraftSettlementCodec.OverflowBoth)
                return line + " Some did not fit in your inventory: part went to storage nearby and the rest was dropped at the workstation.";
            return line;
        }

        // The name the lobby shows for a player, never the id. Trimmed of control characters and bounded.
        private static string SettlementDisplayName(ulong steamId)
        {
            string name = null;
            try { name = SteamFriends.GetFriendPersonaName(new CSteamID(steamId)); }
            catch (Exception) { name = null; }
            if (string.IsNullOrWhiteSpace(name) || name == "[unknown]") return "Another player";
            var clean = new System.Text.StringBuilder(Math.Min(name.Length, 32));
            foreach (char c in name)
            {
                if (clean.Length >= 32) break;
                if (!char.IsControl(c)) clean.Append(c);
            }
            string result = clean.ToString().Trim();
            return result.Length == 0 ? "Another player" : result;
        }

        // A payer in a cutscene, a dialogue or a loading screen cannot take materials back safely; the canceller is
        // told to try again and nothing changes.
        private static bool IsLocalGameBusyForSettlement()
        {
            try
            {
                if (LoadingGUI.is_shown) return true;
                var character = MainGame.me?.player_char;
                return MainGame.me?.player == null || character == null || !character.control_enabled;
            }
            catch (Exception) { return true; }
        }

        // ── Start bookkeeping ───────────────────────────────────────────────────────

        /// <summary>
        /// Called with a successful local start. Records what the order will be proven against (this game's own
        /// list of used items and lease) and, on the host, who the job's payer is: its own player, or nobody when a
        /// worker or an automatic recipe started it.
        /// </summary>
        // Stage 1: a host-paid start records the item documents of the materials it took, so that the host alone can
        // credit them back, also after a restart. A start that cannot be recorded runs as before, with a log line.
        private void RecordHostCustody(CraftComponent craft, long uniqueId, CraftDefinition recipe, List<Item> used)
        {
            if (!IsHost) return;
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || PayerDocumentWriter == null || craft?.wgo == null || used == null || used.Count == 0)
                return;
            if (!startedHere.TryGetValue(uniqueId, out StartedJob started)) return;
            if (custodyStarts.TryGetValue(uniqueId, out StartedJob seen) && ReferenceEquals(seen, started)) return;
            try
            {
                if (!TryBuildCustodyDocuments(craft, recipe, used, out List<byte[]> documents, out byte durabilityIndex, out int credit))
                    return;
                // K-Q4: a held station record of an earlier craft leaves (refunded once) before this job's record is kept.
                if (!ResolveStationRecord(uniqueId)) return;
                // The job that held this station before has ended, so its record leaves before this job's is kept.
                if (custody.TryGetByStation(uniqueId, out CraftPayerCustodyRecord previous) &&
                    previous.State == CraftPayerCustodyState.Held)
                    custody.TryRetire(previous.CustodyId);
                WorldGameObject station = craft.wgo;
                Vector3 at = station.transform.position;
                if (!CraftPayerCustodyRecord.TryCreate(Guid.NewGuid(), LocalSteamId, CraftPayerCustodyState.Held, 0UL,
                        station.unique_id, station.obj_id ?? "", station.custom_tag ?? "", at.x, at.y, at.z, recipe.id,
                        craft.craft_amount, craft.craft_amount, credit, durabilityIndex, documents, out CraftPayerCustodyRecord record) ||
                    !custody.TryAdd(record))
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} The materials of {recipe.id} on {station.obj_id} were not recorded.");
                    return;
                }
                custodyStarts[uniqueId] = started;
                CoopMod.Logger.LogInfo($"{LogPrefix} Recorded the host-paid materials of {recipe.id} on {station.obj_id} " +
                    $"(uid={uniqueId}, {documents.Count} document(s)).");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Recording the host-paid materials failed: {ex.GetType().Name}");
            }
        }

        // The item documents of one start's materials and the durability item's place among them (the shared part of a
        // host-paid and a station-held record). False when the start cannot be recorded; nothing is kept then.
        private bool TryBuildCustodyDocuments(CraftComponent craft, CraftDefinition recipe, List<Item> used,
            out List<byte[]> documents, out byte durabilityIndex, out int credit)
        {
            documents = null;
            durabilityIndex = CraftPayerCustodyRecord.NoDurabilityItem;
            credit = 0;
            var list = new List<byte[]>(used.Count + 1);
            for (int i = 0; i < used.Count; i++)
            {
                byte[] document = PayerDocumentWriter(used[i]);
                if (document == null || document.Length == 0) return false;
                list.Add(document);
            }
            Item durability = recipe.takes_item_durability ? StartDurabilityItemField?.GetValue(craft) as Item : null;
            if (durability != null)
            {
                float need = recipe.dur_needs_item;
                if (need < 0f || need > CraftPayerCustodyRecord.MaximumDurabilityCredit || need != Math.Floor(need))
                    return false;
                credit = (int)need;
                // The durability item must be one of the used items: the game's refund is the used list
                // (CraftComponent.cs:1171-1176), so a separate durability item is not recorded.
                int index = used.FindIndex(item => ReferenceEquals(item, durability));
                if (index < 0)
                {
                    CoopMod.Logger.LogInfo($"{LogPrefix} A durability item outside the used list is not recorded ({recipe.id}).");
                    return false;
                }
                if (index >= CraftPayerCustodyRecord.NoDurabilityItem) return false;
                durabilityIndex = (byte)index;
            }
            documents = list;
            return true;
        }

        // K-Q4 (station custody). A host-run automatic or worker start that took materials and has no personal payer keeps
        // those materials as a station-held record (payer zero), keyed by the station and the custody id minted for this start.
        // A member's selection of an automatic recipe is a member payer (decision CE) and never reaches here.
        private void RecordStationCustody(CraftComponent craft, CraftDefinition recipe, List<Item> used)
        {
            if (!IsHost) return;
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || PayerDocumentWriter == null || craft?.wgo == null || recipe == null ||
                used == null || used.Count == 0)
                return;
            // A zero-time automatic recipe finishes inside its own start, so its materials are already its output.
            if (!craft.is_crafting || craft.current_craft == null || craft.current_craft.id != recipe.id) return;
            long uniqueId = craft.wgo.unique_id;
            try
            {
                if (!TryBuildCustodyDocuments(craft, recipe, used, out List<byte[]> documents, out byte durabilityIndex, out int credit))
                    return;
                if (!ResolveStationRecord(uniqueId)) return;
                WorldGameObject station = craft.wgo;
                Vector3 at = station.transform.position;
                MemberRecordVerdict verdict = CraftPayerMemberCustody.CreateStationRecord(custody, SaveCutItemHold.IsHolding,
                    uniqueId, Guid.NewGuid(), station.obj_id ?? "", station.custom_tag ?? "", at.x, at.y, at.z, recipe.id,
                    craft.craft_amount, credit, durabilityIndex, documents, out _);
                if (verdict != MemberRecordVerdict.Created)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} The station-held materials of {recipe.id} on {station.obj_id} " +
                        $"were not recorded ({verdict}).");
                    return;
                }
                CoopMod.Logger.LogInfo($"{LogPrefix} Recorded the station-held materials of {recipe.id} on {station.obj_id} " +
                    $"(uid={uniqueId}, {documents.Count} document(s)).");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Recording the station-held materials failed: {ex.GetType().Name}");
            }
        }

        // K-Q4: a station's held record from an earlier start belongs to a craft that has ended (a new start needs an idle
        // station), so it is refunded once before a new record is kept. False when that refund did not happen.
        private bool ResolveStationRecord(long uniqueId)
        {
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || !custody.TryGetByStation(uniqueId, out CraftPayerCustodyRecord record) || !record.IsStationHeld)
                return true;
            WorldGameObject station = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
            return station != null && RefundStationRecord(custody, record, station, null, onGround: false);
        }

        /// <summary>
        /// A previous station-held craft must be fully refunded before a new native start can take materials or replace
        /// the station's used-item list. Called before direct CraftReally starts and before the queue native decrements
        /// its current entry. An active recorded job is preserved; its own completion, cancel or update path settles it.
        /// </summary>
        internal bool PrepareStationCustodyBeforeNativeStart(CraftComponent craft)
        {
            if (!IsHost || !IsSyncEnabled || !IsOnline || craft?.wgo == null) return true;
            if (!TryCaptureCraftEventTarget(craft, out CraftEventTarget target) || !target.IsCurrent() ||
                target.Wgo.is_removing)
                return false;

            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || !custody.TryGetByStation(target.UniqueId, out CraftPayerCustodyRecord record) ||
                !record.IsStationHeld)
                return true;

            // Never refund a record while its job is still active. This also refuses an unexpected direct second start
            // before vanilla can replace the current craft's exact used list.
            if (craft.is_crafting) return false;
            return RefundStationRecord(custody, record, target.Wgo, craft, onGround: false);
        }

        /// <summary>
        /// Runs the native demolition start as the sole refund owner for an exact station-held receipt. The live set keeps
        /// the receipt reserved while native callbacks run, so a reentrant cancel/refund cannot run twice and a checkpoint
        /// captured from inside a callback is blocked. The native StartRemovalCraft drop is the one copy of the inputs;
        /// DestroyMe will find no receipt after a successful start. A failure before native mutation keeps the receipt held;
        /// an exception after entering the native body quarantines it and blocks checkpoint publication.
        /// </summary>
        internal NativeStationRemovalStartOutcome RunNativeStationRemovalStartWithReceipt(CraftComponent craft,
            Func<NativeStationRemovalStartOutcome> prepareWorker, Action startNative)
        {
            if (craft?.wgo == null || prepareWorker == null || startNative == null || !IsHost || !IsSyncEnabled || !IsOnline)
                return NativeStationRemovalStartOutcome.NotHandled;

            WorldGameObject station = craft.wgo;
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || !custody.TryGetByStation(station.unique_id, out CraftPayerCustodyRecord record) ||
                record == null || !record.IsStationHeld)
                return NativeStationRemovalStartOutcome.NotHandled;

            if (!station.is_removing || !craft.is_crafting || craft.current_craft == null ||
                !string.Equals(craft.current_craft.id, record.Recipe, StringComparison.Ordinal) ||
                !StationRefundCurrent(custody, record, station, onGround: true) ||
                !custody.TryGet(record.CustodyId, out CraftPayerCustodyRecord current) || !ReferenceEquals(current, record))
                return NativeStationRemovalStartOutcome.Refused;

            // Decode the exact selected/overridden items before the first mutation. The native recipe drop is built from
            // current_craft.needs × craft_amount and can lose quality, durability and override identity; it is suppressed
            // for this invocation after the exact custody documents have been dropped.
            if (PayerDocumentReader == null) return NativeStationRemovalStartOutcome.Refused;
            var refundItems = new List<Item>(record.DocumentCount);
            try
            {
                for (int i = 0; i < record.DocumentCount; i++)
                {
                    Item item = PayerDocumentReader(record.GetDocument(i));
                    if (item == null) return NativeStationRemovalStartOutcome.Refused;
                    refundItems.Add(item);
                }
            }
            catch (Exception)
            {
                return NativeStationRemovalStartOutcome.Refused;
            }
            Item durability = record.DurabilityIndex == CraftPayerCustodyRecord.NoDurabilityItem
                ? null
                : refundItems[record.DurabilityIndex];

            NativeStationRemovalStartOutcome nativeOutcome = NativeStationRemovalStartOutcome.Refused;
            Exception nativeError = null;
            bool retired = custody.TryRefundStationWithOutcome(record.CustodyId, held =>
            {
                if (!ReferenceEquals(held, record) || !StationRefundCurrent(custody, held, station, onGround: true))
                    return CraftPayerCustodyRefundOutcome.Refused;
                bool mutationMayHaveStarted = false;
                try
                {
                    nativeOutcome = prepareWorker();
                    if (nativeOutcome == NativeStationRemovalStartOutcome.Refused)
                        return CraftPayerCustodyRefundOutcome.Refused;
                    if (nativeOutcome == NativeStationRemovalStartOutcome.Interrupted)
                        return CraftPayerCustodyRefundOutcome.InterruptedAfterMutation;
                    mutationMayHaveStarted = nativeOutcome == NativeStationRemovalStartOutcome.Started;
                    if (durability != null && held.DurabilityCredit > 0)
                        durability.durability += held.DurabilityCredit;
                    if (!StationRefundCurrent(custody, held, station, onGround: true))
                        return mutationMayHaveStarted ? CraftPayerCustodyRefundOutcome.InterruptedAfterMutation :
                            CraftPayerCustodyRefundOutcome.Refused;
                    mutationMayHaveStarted = true;
                    station.DropItems(refundItems, Direction.None);
                    if (!StationRefundCurrent(custody, held, station, onGround: true))
                        return CraftPayerCustodyRefundOutcome.InterruptedAfterMutation;
                    startNative();
                    if (station.is_removed || !station.is_removing)
                        return CraftPayerCustodyRefundOutcome.InterruptedAfterMutation;
                    nativeOutcome = NativeStationRemovalStartOutcome.Started;
                    return CraftPayerCustodyRefundOutcome.Credited;
                }
                catch (Exception ex)
                {
                    nativeError = ex;
                    nativeOutcome = NativeStationRemovalStartOutcome.Interrupted;
                    return mutationMayHaveStarted ? CraftPayerCustodyRefundOutcome.InterruptedAfterMutation :
                        CraftPayerCustodyRefundOutcome.Refused;
                }
            });

            if (nativeError != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(nativeError).Throw();
            if (retired && nativeOutcome == NativeStationRemovalStartOutcome.Started)
                return NativeStationRemovalStartOutcome.Started;
            return nativeOutcome == NativeStationRemovalStartOutcome.Interrupted ||
                custody.IsRefundInterrupted(record.CustodyId)
                    ? NativeStationRemovalStartOutcome.Interrupted
                    : NativeStationRemovalStartOutcome.Refused;
        }

        // K-Q4: credits a station-held record once. Every document is read before anything changes (fail closed). The credit
        // runs under the set's lock and retires the record only when it reports success, so a second call is refused.
        // The items go into the station's storage, and what fits nowhere is dropped at the station (as the game does), or
        // all of them are dropped at once when the station itself is being removed. A craft's used list is emptied first,
        // so the game's own cancel returns nothing: the refund is this one.
        private bool RefundStationRecord(CraftPayerCustodyLiveSet custody, CraftPayerCustodyRecord record,
            WorldGameObject station, CraftComponent craft, bool onGround)
        {
            if (!IsHost || custody == null || !ReferenceEquals(CraftPayerCustodyLiveRegistry.Current, custody) ||
                record == null || !record.IsStationHeld || station == null || PayerDocumentReader == null ||
                !StationRefundCurrent(custody, record, station, onGround) ||
                craft != null && (!ReferenceEquals(craft.wgo, station) || StartUsedItemsField == null) ||
                !custody.TryGet(record.CustodyId, out CraftPayerCustodyRecord current) || !ReferenceEquals(current, record))
                return false;
            var items = new List<Item>(record.DocumentCount);
            try
            {
                for (int i = 0; i < record.DocumentCount; i++)
                {
                    Item item = PayerDocumentReader(record.GetDocument(i));
                    if (item == null) return false;
                    items.Add(item);
                }
            }
            catch (Exception)
            {
                return false;
            }
            Item durability = record.DurabilityIndex == CraftPayerCustodyRecord.NoDurabilityItem ? null : items[record.DurabilityIndex];
            bool mutationMayHaveStarted = false;
            bool credited = custody.TryRefundStationWithOutcome(record.CustodyId, held =>
            {
                try
                {
                    if (!StationRefundCurrent(custody, held, station, onGround))
                        return CraftPayerCustodyRefundOutcome.Refused;
                    if (durability != null && held.DurabilityCredit > 0)
                    {
                        mutationMayHaveStarted = true;
                        durability.durability += held.DurabilityCredit;
                    }
                    if (craft != null) StartUsedItemsField?.SetValue(craft, new List<Item>());
                    if (onGround)
                    {
                        if (!StationRefundCurrent(custody, held, station, onGround))
                            return mutationMayHaveStarted ? CraftPayerCustodyRefundOutcome.InterruptedAfterMutation :
                                CraftPayerCustodyRefundOutcome.Refused;
                        mutationMayHaveStarted = true;
                        station.DropItems(items, Direction.None);
                        if (!StationRefundCurrent(custody, held, station, onGround))
                            return CraftPayerCustodyRefundOutcome.InterruptedAfterMutation;
                    }
                    else
                    {
                        CreditInsertion insertion = PutCreditedItems(items, station, station, new SettleExecution(),
                            () => StationRefundCurrent(custody, held, station, onGround),
                            () => mutationMayHaveStarted = true);
                        if (insertion != CreditInsertion.Credited)
                            return mutationMayHaveStarted ? CraftPayerCustodyRefundOutcome.InterruptedAfterMutation :
                                CraftPayerCustodyRefundOutcome.Refused;
                    }
                    return CraftPayerCustodyRefundOutcome.Credited;
                }
                catch (Exception)
                {
                    return mutationMayHaveStarted ? CraftPayerCustodyRefundOutcome.InterruptedAfterMutation :
                        CraftPayerCustodyRefundOutcome.Refused;
                }
            });
            if (credited)
                CoopMod.Logger.LogInfo($"{LogPrefix} Refunded the station-held materials of {record.Recipe} on {station.obj_id} " +
                    $"once ({(onGround ? "as ground drops" : "into the station")}).");
            else if (custody.IsRefundInterrupted(record.CustodyId))
                CoopMod.Logger.LogWarning($"{LogPrefix} The station-held refund of {record.Recipe} on {station.obj_id} was interrupted after mutation began; " +
                    "the record remains held and checkpoint publication is blocked until the prior coherent checkpoint is loaded.");
            return credited;
        }

        private static bool StationRefundCurrent(CraftPayerCustodyLiveSet custody,
            CraftPayerCustodyRecord record, WorldGameObject station, bool onGround)
        {
            if (custody == null || record == null || station == null ||
                !ReferenceEquals(CraftPayerCustodyLiveRegistry.Current, custody) ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(record.StationUniqueId, false), station) ||
                station.unique_id != record.StationUniqueId ||
                !string.Equals(station.obj_id ?? "", record.StationObjectId, StringComparison.Ordinal) ||
                !string.Equals(station.custom_tag ?? "", record.StationTag, StringComparison.Ordinal) ||
                (onGround ? !station.is_removing : station.is_removed))
                return false;
            return custody.TryGet(record.CustodyId, out CraftPayerCustodyRecord current) &&
                ReferenceEquals(current, record);
        }

        // K-Q4: a loaded station that no longer runs the record's recipe, with no completion or cancel that reached the host,
        // is a craft that was lost (a reload): its materials are refunded once. A running craft keeps the record and lowers
        // its remaining amount. An unloaded station keeps the record.
        private void UpdateStationRecord(CraftPayerCustodyLiveSet custody, CraftPayerCustodyRecord record)
        {
            WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(record.StationUniqueId, false);
            CraftComponent craft = wgo?.components?.craft;
            bool runs = craft != null && craft.is_crafting && craft.current_craft != null && craft.current_craft.id == record.Recipe;
            if (runs)
            {
                if (craft.craft_amount >= 1 && craft.craft_amount < record.RemainingAmount)
                    custody.TryLowerRemaining(record.CustodyId, craft.craft_amount);
                return;
            }
            if (!CraftStationCustody.RefundsWhenIdle(record, wgo != null, runs)) return;
            if (RefundStationRecord(custody, record, wgo, craft, onGround: false))
                CoopMod.Logger.LogInfo($"{LogPrefix} The craft {record.Recipe} on {wgo.obj_id} ended without a completion; its materials were refunded once.");
        }

        // K-Q4: the game finished a unit of a craft (GameSave.OnFinishedCraft ran). The last unit retires a station-held record;
        // earlier units keep it, and the tick lowers its remaining amount.
        internal void RetireStationRecordOnUnitCompleted(CraftComponent component, CraftDefinition craft)
        {
            if (!IsHost || component?.wgo == null || craft == null) return;
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || !custody.TryGetByStation(component.wgo.unique_id, out CraftPayerCustodyRecord record)) return;
            if (!CraftStationCustody.RetiresOnLastUnit(record, craft.id, component.craft_amount)) return;
            if (custody.TryRetire(record.CustodyId))
                CoopMod.Logger.LogInfo($"{LogPrefix} The station-held materials of {record.Recipe} on {component.wgo.obj_id} " +
                    "were consumed by the finished craft; the record is retired.");
        }

        // K-Q4: the host's own cancel of a station-held craft refunds the record before the game's cancel runs, so the game
        // drops nothing for the same materials. Only the host's game does this; a member's cancel never reaches a record.
        internal bool RefundStationRecordBeforeCancel(CraftComponent craft)
        {
            if (!IsHost || craft?.wgo == null || !craft.is_crafting) return true;
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || !custody.TryGetByStation(craft.wgo.unique_id, out CraftPayerCustodyRecord record)) return true;
            if (!CraftStationCustody.RefundsOnHostCancel(record, IsHost, craft.current_craft?.id)) return true;
            return RefundStationRecord(custody, record, craft.wgo, craft, onGround: false);
        }

        // K-Q4: a station removed by the game's own removal (is_removing, set by MarkForRemoval) refunds its held materials as
        // ground drops at the station, once. Any other destruction keeps the record (CraftStationCustody.RefundsOnDestroy).
        internal bool RefundStationRecordOnRemoval(WorldGameObject station)
        {
            if (!IsHost || station == null || station.unique_id <= 0L) return true;
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || !custody.TryGetByStation(station.unique_id, out CraftPayerCustodyRecord record) ||
                !CraftStationCustody.RefundsOnDestroy(record, station.is_removing))
                return true;
            return RefundStationRecord(custody, record, station, null, onGround: true);
        }

        // Stage 1: after a restart the payer record of a host-paid job is gone with the process, but the host's custody
        // record still names its payer and recipe, so the job's payer is taken from it again.
        private bool RestoreHostPayerFromCustody(long uniqueId, string recipeId)
        {
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || !custody.TryGetByStation(uniqueId, out CraftPayerCustodyRecord record) ||
                !CraftPayerMemberCustody.RoutesPayerAfterRestart(record, recipeId))
                return false;
            RecordJobPayer(uniqueId, record.Payer, recipeId, 0U);
            return jobPayers.ContainsKey(uniqueId);
        }

        // The retire that closes a credit: the host's record of this order's station, once it was credited.
        private static void RetireHostCustodyAfterCredit(SettleOrderJob job)
        {
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody != null && custody.TryGetByStation(job.Station.UniqueId, out CraftPayerCustodyRecord record) &&
                record.State == CraftPayerCustodyState.RefundOwed && record.Canceller == job.Requester)
                custody.TryRetire(record.CustodyId);
        }

        // Stage 1: after a restart the host's game holds no record of the craft's materials, so the credit is rebuilt
        // from the host's own custody record. The credit and the retire run inside TryRefund, under the set's lock.
        private bool CreditRestoredHostCustody(SettleOrderJob job, WorldGameObject station, CraftComponent craft,
            CraftSnapshotContext context, CraftEventTarget target, SettleExecution result)
        {
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || PayerDocumentReader == null ||
                !custody.TryGetByStation(job.Station.UniqueId, out CraftPayerCustodyRecord record) ||
                record.State != CraftPayerCustodyState.RefundOwed || record.Canceller != job.Requester ||
                record.Recipe != job.RecipeId)
                return false;
            if (!craft.is_crafting || craft.current_craft == null || craft.current_craft.id != job.RecipeId ||
                craft.craft_amount != job.Amount)
            { result.Outcome = CraftSettlementCodec.ResultOtherJob; return true; }
            // A native save keeps the used list (CraftComponent.cs:1477 and 1541): then the list is the source of WHAT is
            // refunded, and the record is the source of WHO and WHICH job. An empty list means the game kept none, and the
            // record's documents are the refund.
            var native = StartUsedItemsField?.GetValue(craft) as List<Item>;
            bool useNative = native != null && native.Count != 0;

            // The refund is the whole start batch: units completed since the start lower craft_amount and leave the
            // used list alone (CraftComponent.cs:1220-1233 and 1158-1176). So the record's documents are the refund once its
            // remaining amount agrees with the station; a station that makes more than the record says credits nothing.
            if (!SyncHostCustodyRemaining(custody, record, craft))
            {
                if (!custodyMismatchNoted)
                {
                    custodyMismatchNoted = true;
                    CoopMod.Logger.LogWarning($"{LogPrefix} The craft {record.Recipe} on {station.obj_id} makes " +
                        $"{craft.craft_amount} unit(s) but its record holds {record.RemainingAmount}; nothing is refunded.");
                }
                result.Outcome = CraftSettlementCodec.ResultOtherJob;
                return true;
            }
            // Lowering the remaining amount replaces this immutable record. Capture that exact current version before
            // the credit starts; the callback predicate pins it through every native insertion and any reentrant work.
            if (!custody.TryGet(record.CustodyId, out CraftPayerCustodyRecord currentRecord) ||
                currentRecord.State != CraftPayerCustodyState.RefundOwed ||
                currentRecord.Payer != context.Session.LocalActorSteamId ||
                currentRecord.Canceller != job.Requester || currentRecord.StationUniqueId != job.Station.UniqueId ||
                currentRecord.Recipe != job.RecipeId)
            { result.Outcome = CraftSettlementCodec.ResultFailed; return true; }
            record = currentRecord;

            var items = new List<Item>(record.DocumentCount);
            try
            {
                for (int i = 0; i < record.DocumentCount; i++)
                {
                    Item item = PayerDocumentReader(record.GetDocument(i));
                    if (item == null) { result.Outcome = CraftSettlementCodec.ResultFailed; return true; }
                    items.Add(item);
                }
            }
            catch (Exception)
            {
                result.Outcome = CraftSettlementCodec.ResultFailed;
                return true;
            }
            if (useNative) return CreditFromNativeList(job, station, craft, context, target, custody, record, native, items, result);
            Item durability = record.DurabilityIndex == CraftPayerCustodyRecord.NoDurabilityItem
                ? null : items[record.DurabilityIndex];
            // The credit is attributed to a craft-cancel operation, as the game's own refund of a failed start is.
            NativeProducerScope scope = null;
            try { scope = BeginNativeFailedStartAttribution(job.RecipeId, items, station); }
            catch (Exception) { scope = null; }
            bool credited = false;
            try
            {
                credited = custody.TryRefundWithOutcome(record.CustodyId,
                    held => CreditRestoredItems(held, items, durability, station, context.Player, result,
                        RefundCreditCurrent(custody, held, job, context, target, station, craft)));
            }
            finally
            {
                try
                {
                    if (scope != null)
                    {
                        result.RefundOpId = scope.Operation.OperationId;
                        scope.Close(credited ? NativeProducerOutcome.Completed : NativeProducerOutcome.Aborted);
                    }
                }
                catch (Exception) { }
            }
            result.Outcome = credited ? CraftSettlementCodec.ResultSettled : CraftSettlementCodec.ResultFailed;
            if (!credited && custody.IsRefundInterrupted(record.CustodyId))
                CoopMod.Logger.LogWarning($"{LogPrefix} The restored refund of {record.Recipe} on {station.obj_id} was interrupted after mutation began; " +
                    "the payer record remains held and checkpoint publication is blocked until the prior coherent checkpoint is loaded.");
            if (credited && context.IsCurrent()) ShowSettlementNotice(PayerNotice(job.Requester, result.Overflow));
            return true;
        }

        // The native list is credited to the record's payer and taken off the station in one decision body: the credit
        // first, then the consume (the live path's order, CraftSync.Settlement.cs:1551 and 1622), then the retire, which is
        // TryRefund's own step. A list that does not match the record credits nothing and leaves the station untouched.
        private bool CreditFromNativeList(SettleOrderJob job, WorldGameObject station, CraftComponent craft,
            CraftSnapshotContext context, CraftEventTarget target, CraftPayerCustodyLiveSet custody,
            CraftPayerCustodyRecord record,
            List<Item> native, List<Item> documents, SettleExecution result)
        {
            if (!NativeListMatchesRecord(native, documents))
            {
                if (!custodyNativeMismatchNoted)
                {
                    custodyNativeMismatchNoted = true;
                    CoopMod.Logger.LogWarning($"{LogPrefix} The used items of {record.Recipe} on {station.obj_id} do not match " +
                        "its custody record (ids, counts or amount); nothing is refunded and the station is left as it is.");
                }
                result.Outcome = CraftSettlementCodec.ResultOtherJob;
                return true;
            }
            Item durability = null;
            if (record.DurabilityIndex != CraftPayerCustodyRecord.NoDurabilityItem)
            {
                string key = ItemKey(documents[record.DurabilityIndex]);
                durability = native.Find(item => ItemKey(item) == key);
            }
            NativeProducerScope scope = null;
            try { scope = BeginNativeFailedStartAttribution(job.RecipeId, native, station); }
            catch (Exception) { scope = null; }
            bool credited = false;
            try
            {
                credited = custody.TryRefundWithOutcome(record.CustodyId, held =>
                {
                    CraftPayerCustodyRefundOutcome inserted = CreditRestoredItems(held, native, durability, station,
                        context.Player, result, RefundCreditCurrent(custody, held, job, context, target, station, craft));
                    if (inserted != CraftPayerCustodyRefundOutcome.Credited) return inserted;
                    try
                    {
                        var emptyUsed = new List<Item>();
                        StartUsedItemsField.SetValue(craft, emptyUsed);
                        if (!ReferenceEquals(StartUsedItemsField.GetValue(craft), emptyUsed))
                            return CraftPayerCustodyRefundOutcome.InterruptedAfterMutation;
                        try { RestoredCreditObserver?.Invoke(craft); }
                        catch (Exception ex)
                        {
                            CoopMod.Logger.LogWarning($"{LogPrefix} A restored credit observer failed after the station list was consumed: {ex.GetType().Name}");
                            return CraftPayerCustodyRefundOutcome.InterruptedAfterMutation;
                        }
                        return CraftPayerCustodyRefundOutcome.Credited;
                    }
                    catch (Exception)
                    {
                        // The payer inventory is already credited; a failed or uncertain list consume must not make the
                        // refundable record retryable.
                        return CraftPayerCustodyRefundOutcome.InterruptedAfterMutation;
                    }
                });
            }
            finally
            {
                try
                {
                    if (scope != null)
                    {
                        result.RefundOpId = scope.Operation.OperationId;
                        scope.Close(credited ? NativeProducerOutcome.Completed : NativeProducerOutcome.Aborted);
                    }
                }
                catch (Exception) { }
            }
            result.Outcome = credited ? CraftSettlementCodec.ResultSettled : CraftSettlementCodec.ResultFailed;
            if (!credited && custody.IsRefundInterrupted(record.CustodyId))
                CoopMod.Logger.LogWarning($"{LogPrefix} The restored refund of {record.Recipe} on {station.obj_id} was interrupted after mutation began; " +
                    "the payer record remains held and checkpoint publication is blocked until the prior coherent checkpoint is loaded.");
            if (credited && context.IsCurrent()) ShowSettlementNotice(PayerNotice(job.Requester, result.Overflow));
            return true;
        }

        // The same items, by id and count, in any order: the native list and the record's documents.
        private static bool NativeListMatchesRecord(List<Item> native, List<Item> documents)
        {
            if (native.Count != documents.Count) return false;
            var expected = new List<string>(documents.Count);
            var actual = new List<string>(native.Count);
            foreach (Item item in documents)
            {
                string key = ItemKey(item);
                if (key == null) return false;
                expected.Add(key);
            }
            foreach (Item item in native)
            {
                string key = ItemKey(item);
                if (key == null) return false;
                actual.Add(key);
            }
            expected.Sort(StringComparer.Ordinal);
            actual.Sort(StringComparer.Ordinal);
            for (int i = 0; i < expected.Count; i++)
                if (expected[i] != actual[i]) return false;
            return true;
        }

        private static string ItemKey(Item item) => item == null ? null : item.id + "|" + item.value;

        // The record's remaining amount follows the station: it can only go down, as units complete. A station that makes
        // more than the record holds does not match it.
        private static bool SyncHostCustodyRemaining(CraftPayerCustodyLiveSet custody, CraftPayerCustodyRecord record,
            CraftComponent craft)
        {
            int amount = craft.craft_amount;
            if (amount < 1 || amount > record.RemainingAmount) return false;
            return amount == record.RemainingAmount || custody.TryLowerRemaining(record.CustodyId, amount);
        }

        // The restored refund's current-record check follows the actor, order, exact immutable receipt, captured station,
        // native craft and authorized session through every inventory/storage/drop callback.
        private static Func<bool> RefundCreditCurrent(CraftPayerCustodyLiveSet custody,
            CraftPayerCustodyRecord record, SettleOrderJob job, CraftSnapshotContext context,
            CraftEventTarget target, WorldGameObject station, CraftComponent craft)
        {
            return () =>
            {
                if (custody == null || record == null || job?.Station == null || context == null || target == null ||
                    station == null || craft == null || !context.Host || !ReferenceEquals(context.Session, job.Session) ||
                    context.Session == null || context.Session.LocalActorSteamId != record.Payer ||
                    !context.IsCurrent() || !context.Authorize(outgoing: true) || !context.IsCurrent() ||
                    !target.IsCurrent() || !ReferenceEquals(target.Context, context) ||
                    !ReferenceEquals(target.Wgo, station) || !ReferenceEquals(target.Craft, craft) ||
                    station.is_removed || station.unique_id != record.StationUniqueId ||
                    station.obj_id != job.Station.ObjId || station.custom_tag != job.Station.CustomTag ||
                    !station.transform.position.x.Equals(job.Station.PosX) ||
                    !station.transform.position.y.Equals(job.Station.PosY) ||
                    !station.transform.position.z.Equals(job.Station.PosZ) ||
                    !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(record.StationUniqueId, false), station) ||
                    !ReferenceEquals(station.components?.craft, craft) || !craft.is_crafting ||
                    craft.current_craft == null || craft.current_craft.id != job.RecipeId ||
                    craft.craft_amount != job.Amount || record.State != CraftPayerCustodyState.RefundOwed ||
                    record.Canceller != job.Requester || record.Recipe != job.RecipeId ||
                    record.StationUniqueId != job.Station.UniqueId ||
                    !ReferenceEquals(CraftPayerCustodyLiveRegistry.Current, custody) ||
                    !custody.TryGet(record.CustodyId, out CraftPayerCustodyRecord current) ||
                    !ReferenceEquals(current, record))
                    return false;
                return true;
            };
        }

        private static CraftPayerCustodyRefundOutcome CreditRestoredItems(CraftPayerCustodyRecord record,
            List<Item> items, Item durability,
            WorldGameObject station, WorldGameObject player, SettleExecution result, Func<bool> isCurrent)
        {
            bool mutationMayHaveStarted = false;
            try
            {
                // A refusal at entry is known to be pre-mutation, so the record may safely return to Held.
                if (isCurrent == null || !isCurrent()) return CraftPayerCustodyRefundOutcome.Refused;
                if (durability != null && record.DurabilityCredit > 0)
                {
                    durability.durability += record.DurabilityCredit;
                    mutationMayHaveStarted = true;
                }
                if (!isCurrent())
                    return mutationMayHaveStarted ? CraftPayerCustodyRefundOutcome.InterruptedAfterMutation :
                        CraftPayerCustodyRefundOutcome.Refused;

                // Once the native player insertion begins, an exception or a stale callback cannot prove how much was
                // applied. Keep RefundOwed and block checkpoint publication instead of replaying it on load.
                CreditInsertion inserted = PutCreditedItems(items, station, player, result, isCurrent,
                    () => mutationMayHaveStarted = true);
                if (inserted == CreditInsertion.Credited) return CraftPayerCustodyRefundOutcome.Credited;
                if (inserted == CreditInsertion.NotCurrent && !mutationMayHaveStarted)
                    return CraftPayerCustodyRefundOutcome.Refused;
                return mutationMayHaveStarted ? CraftPayerCustodyRefundOutcome.InterruptedAfterMutation :
                    CraftPayerCustodyRefundOutcome.Refused;
            }
            catch (Exception)
            {
                return mutationMayHaveStarted ? CraftPayerCustodyRefundOutcome.InterruptedAfterMutation :
                    CraftPayerCustodyRefundOutcome.Refused;
            }
        }

        // WP-6 stage 2 (iv): the one insertion of a credit, shared by the live credit, the restored host custody and the restart
        // credit. The items go into the payer's inventory, the leftovers into the station's storage, and what fits nowhere is
        // dropped. stillCurrent is asked at the points where a callback can change the captured actor, session or target.
        private enum CreditInsertion : byte
        {
            Credited = 1,
            NotCurrent = 2,
            StaleAfterNativeCallback = 3
        }

        private static CreditInsertion PutCreditedItems(List<Item> items, WorldGameObject station, WorldGameObject player,
            SettleExecution result, Func<bool> stillCurrent, Action mutationStarting = null)
        {
            // Fail closed: a credit without its caller's predicate inserts nothing.
            if (stillCurrent == null || !stillCurrent()) return CreditInsertion.NotCurrent;
            var toPut = new List<Item>(items);
            mutationStarting?.Invoke();
            player.TryPutToInventory(toPut, out List<Item> leftovers);
            if (!stillCurrent()) return CreditInsertion.StaleAfterNativeCallback;
            result.Credited = Math.Max(0, items.Count - (leftovers?.Count ?? 0));
            byte overflow = CraftSettlementCodec.OverflowNone;
            if (leftovers != null && leftovers.Count > 0)
            {
                int before = TotalValue(leftovers);
                if (!stillCurrent()) return CreditInsertion.NotCurrent;
                station.PutToAllPossibleInventories(leftovers, out List<Item> cannotPut);
                if (!stillCurrent()) return CreditInsertion.StaleAfterNativeCallback;
                int after = cannotPut == null ? 0 : TotalValue(cannotPut);
                if (after < before) overflow |= CraftSettlementCodec.OverflowStorage;
                if (cannotPut != null && cannotPut.Count > 0 && after > 0)
                {
                    if (!stillCurrent()) return CreditInsertion.NotCurrent;
                    station.DropItems(cannotPut, Direction.None);
                    if (!stillCurrent()) return CreditInsertion.StaleAfterNativeCallback;
                    overflow |= CraftSettlementCodec.OverflowDropped;
                }
            }
            result.Overflow = overflow;
            return CreditInsertion.Credited;
        }

        // WP-6 stage 2 (iv): a member payer whose game restarted has no start record for the station. The restore order's documents
        // are credited into this payer's own player, and the marker records the id in the same step. Every condition of the gate must
        // hold; any other case answers ResultNoRecord and changes nothing. An id the marker already holds is answered AlreadySettled,
        // with no credit: a repeated restore for the same record.
        private void CreditRestoredDocuments(SettleOrderJob job, WorldGameObject station, CraftComponent craft,
            CraftSnapshotContext context, SettleExecution result)
        {
            result.Outcome = CraftSettlementCodec.ResultNoRecord;
            LocalPayerCreditMarkerStore store = LocalPayerCreditMarkerStore.Local;
            ulong payer = context.Session.LocalActorSteamId;
            bool namesPayer = job.Session != null && job.Session.LocalActorSteamId == payer;
            PayerCreditDecision decision = store.Decide(payer, job.CustodyId);
            if (decision == PayerCreditDecision.AlreadyCredited && job.Restore && namesPayer)
            { result.Outcome = CraftSettlementCodec.ResultAlreadySettled; return; }
            List<Item> items = null;
            bool documentsOk = PayerDocumentReader != null && PayerDocumentWriter != null &&
                job.RestoreDocuments != null &&
                CraftRestoreDocuments.TryAdmit(job.RestoreDocuments, PayerDocumentReader, PayerDocumentWriter, out items);
            if (!CraftRestartCreditGate.Admit(job.Restore, namesPayer, job.CustodyId != Guid.Empty,
                    startedHere.ContainsKey(job.Station.UniqueId), !craft.is_crafting, decision, documentsOk)) return;
            if (!CreditRestoredItems(job, station, context, items, result)) return;
            result.Outcome = CraftSettlementCodec.ResultSettled;
            if (context.IsCurrent()) ShowSettlementNotice(PayerNotice(job.Requester, result.Overflow));
        }

        // WP-6 stage 2 (R4): a restore order for a payer whose own start is still recorded, but whose used list is no longer the list
        // that start built (another player's work, a reload). The host's copy of the start is credited once, on the restart's marker
        // decision, and then the started job is consumed the way a settled cancel consumes it: the list is emptied, so the game's own
        // cancel cannot refund it a second time. A held id is answered AlreadySettled. Any other case answers ResultNoRecord.
        private void CreditReplacedRecord(SettleOrderJob job, WorldGameObject station, CraftComponent craft,
            CraftSnapshotContext context, StartedJob started, SettleExecution result)
        {
            result.Outcome = CraftSettlementCodec.ResultNoRecord;
            LocalPayerCreditMarkerStore store = LocalPayerCreditMarkerStore.Local;
            ulong payer = context.Session.LocalActorSteamId;
            bool namesPayer = job.Session != null && job.Session.LocalActorSteamId == payer;
            PayerCreditDecision decision = store.Decide(payer, job.CustodyId);
            if (decision == PayerCreditDecision.AlreadyCredited && job.Restore && namesPayer)
            { result.Outcome = CraftSettlementCodec.ResultAlreadySettled; return; }
            var used = StartUsedItemsField?.GetValue(craft) as List<Item>;
            bool listReplaced = used == null || !ReferenceEquals(used, started.Used) || used.Count == 0;
            bool sameJob = started.RecipeId == job.RecipeId && started.LeaseRevision == job.LeaseRevision &&
                craft.is_crafting && craft.current_craft != null && craft.current_craft.id == job.RecipeId &&
                craft.craft_amount == job.Amount;
            List<Item> items = null;
            bool documentsOk = PayerDocumentReader != null && PayerDocumentWriter != null &&
                job.RestoreDocuments != null &&
                CraftRestoreDocuments.TryAdmit(job.RestoreDocuments, PayerDocumentReader, PayerDocumentWriter, out items);
            if (!CraftReplacedCreditGate.Admit(job.Restore, namesPayer, job.CustodyId != Guid.Empty, sameJob, listReplaced,
                    decision, documentsOk)) return;
            if (!CreditRestoredItems(job, station, context, items, result)) return;
            // The credit and its marker are done. The consume comes second, so a failure in between can only duplicate, and the
            // marker answers the next order AlreadySettled.
            StartUsedItemsField.SetValue(craft, new List<Item>());
            if (!startedHere.TryGetValue(job.Station.UniqueId, out StartedJob currentStarted) ||
                !ReferenceEquals(currentStarted, started))
            { result.Outcome = CraftSettlementCodec.ResultFailed; return; }
            startedHere.Remove(job.Station.UniqueId);
            result.Outcome = CraftSettlementCodec.ResultSettled;
            if (context.IsCurrent()) ShowSettlementNotice(PayerNotice(job.Requester, result.Overflow));
        }

        // Note DV: the ended-craft restore. The credit and the marker come first; the started job and its used list are cleared
        // after, as CreditReplacedRecord does, so a failure in between can only duplicate, and the marker answers the next order.
        private void CreditEndedRestore(SettleOrderJob job, WorldGameObject station, CraftComponent craft,
            CraftSnapshotContext context, StartedJob started, SettleExecution result)
        {
            result.Outcome = CraftSettlementCodec.ResultOtherJob;
            LocalPayerCreditMarkerStore store = LocalPayerCreditMarkerStore.Local;
            ulong payer = context.Session.LocalActorSteamId;
            bool namesPayer = job.Session != null && job.Session.LocalActorSteamId == payer;
            PayerCreditDecision decision = store.Decide(payer, job.CustodyId);
            if (decision == PayerCreditDecision.AlreadyCredited && namesPayer)
            { result.Outcome = CraftSettlementCodec.ResultAlreadySettled; return; }
            var used = StartUsedItemsField?.GetValue(craft) as List<Item>;
            bool listReplaced = used == null || !ReferenceEquals(used, started.Used) || used.Count == 0;
            List<Item> items = null;
            bool documentsOk = PayerDocumentReader != null && PayerDocumentWriter != null &&
                job.RestoreDocuments != null &&
                CraftRestoreDocuments.TryAdmit(job.RestoreDocuments, PayerDocumentReader, PayerDocumentWriter, out items);
            if (!CraftEndedRestoreCreditGate.Admit(job.Restore, namesPayer, job.CustodyId != Guid.Empty, !craft.is_crafting,
                    listReplaced, decision, documentsOk)) return;
            if (!CreditRestoredItems(job, station, context, items, result)) return;
            if (used != null && StartUsedItemsField != null) StartUsedItemsField.SetValue(craft, new List<Item>());
            if (startedHere.TryGetValue(job.Station.UniqueId, out StartedJob current) && ReferenceEquals(current, started))
                startedHere.Remove(job.Station.UniqueId);
            result.Outcome = CraftSettlementCodec.ResultSettled;
            if (context.IsCurrent()) ShowSettlementNotice(PayerNotice(job.Requester, result.Overflow));
        }

        // The credit of admitted restore documents: the durability credit, the items into the payer's inventory, and then the id
        // in the payer's marker. The caller has passed its gate. A false answer names its outcome in result and credits nothing
        // that was not already reported as failed.
        private bool CreditRestoredItems(SettleOrderJob job, WorldGameObject station, CraftSnapshotContext context,
            List<Item> items, SettleExecution result)
        {
            if (job.DurabilityIndex != CraftPayerCustodyRecord.NoDurabilityItem && job.DurabilityIndex >= items.Count)
            { result.Outcome = CraftSettlementCodec.ResultNoRecord; return false; }
            if (!context.IsCurrent()) { result.Outcome = CraftSettlementCodec.ResultFailed; return false; }
            Item durability = job.DurabilityIndex == CraftPayerCustodyRecord.NoDurabilityItem ? null : items[job.DurabilityIndex];
            if (durability != null && job.DurabilityCredit > 0) durability.durability += job.DurabilityCredit;
            if (PutCreditedItems(items, station, context.Player, result, context.IsCurrent) != CreditInsertion.Credited)
            { result.Outcome = CraftSettlementCodec.ResultFailed; return false; }
            if (!LocalPayerCreditMarkerStore.Local.TryRecordCredit(context.Session.LocalActorSteamId, job.CustodyId,
                    PayerCreditDecision.Credit, out PayerCreditMarkerFailure markFailure))
                CoopMod.Logger.LogWarning($"{LogPrefix} The restored credit of {job.RecipeId} was not recorded in the payer marker ({markFailure}).");
            return true;
        }

        // Stage 1 and R8: a RefundOwed record that no live settlement carries goes back to Held, for a host-paid and a member-paid
        // record alike, so that a lost order or a host restart cannot block other cancellers. A member's record of a craft that
        // ended is retired without a credit (D-b). A Held record of a station that no longer runs its recipe is retired, because
        // its craft has ended and the save holds the outcome. A station that is not loaded keeps its record. Runs on the host's
        // tick, after the settlements.
        private void UpdateHostCustodyRecords()
        {
            CraftPayerCustodyLiveSet custody = CraftPayerCustodyLiveRegistry.Current;
            if (custody == null || !IsHost) return;
            foreach (CraftPayerCustodyRecord record in custody.Entries())
            {
                // Note DV: an owed-to-away record waits for its payer's bind. No order is live for it, so R8 never reverts it,
                // and the craft's end never retires it: the materials stay until the payer's restore result.
                if (CraftPayerMemberCustody.IsOwedToAway(record)) continue;
                if (record.IsStationHeld)
                {
                    UpdateStationRecord(custody, record);
                    continue;
                }
                if (record.State == CraftPayerCustodyState.RefundOwed)
                {
                    if (CraftPayerMemberCustody.RetiresWithoutCreditWhenEnded(record, LocalSteamId) && !CraftStillRuns(record) &&
                        custody.TryRetire(record.CustodyId))
                    {
                        // D-b: the product was consumed; the member's refund is retired without a credit.
                        CoopMod.Logger.LogInfo($"{LogPrefix} The craft {record.Recipe} ended while its refund was owed; its record is retired without a credit.");
                    }
                    else if (CraftPayerMemberCustody.RevertsWhenUnordered(record) &&
                        !HasSettlementFor(record.CustodyId) && custody.TryRevert(record.CustodyId))
                        CoopMod.Logger.LogInfo($"{LogPrefix} A refund of {record.Recipe} was not ordered; its record is held again.");
                    continue;
                }
                WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(record.StationUniqueId, false);
                if (wgo == null) continue;
                CraftComponent craft = wgo.components?.craft;
                if (craft != null && craft.is_crafting && craft.current_craft != null &&
                    craft.current_craft.id == record.Recipe)
                {
                    if (craft.craft_amount >= 1 && craft.craft_amount < record.RemainingAmount)
                        custody.TryLowerRemaining(record.CustodyId, craft.craft_amount);
                    continue;
                }
                if (custody.TryRetire(record.CustodyId))
                    CoopMod.Logger.LogInfo($"{LogPrefix} The craft {record.Recipe} on {wgo.obj_id} has ended; its record is retired.");
            }
        }

        private static bool CraftStillRuns(CraftPayerCustodyRecord record)
        {
            WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(record.StationUniqueId, false);
            CraftComponent craft = wgo?.components?.craft;
            return craft != null && craft.is_crafting && craft.current_craft != null && craft.current_craft.id == record.Recipe;
        }

        private bool HasSettlementFor(Guid custodyId)
        {
            foreach (Settlement settlement in settlements.Values)
                if (settlement.CustodyId == custodyId) return true;
            return false;
        }

        private void RecordLocalStart(CraftComponent craft, long uniqueId, NativeStartCustody nativeStart, Func<bool> isCurrent = null)
        {
            try
            {
                if (isCurrent != null && !isCurrent()) return;
                CraftDefinition recipe = craft.current_craft;
                if (isCurrent != null && !isCurrent()) return;
                // Phase B STORY-03 (B4): the host's own start mints the operation of its job, so a player who continues it can name it.
                ulong hostOperation = IsHost ? MintHostJobOperation(uniqueId, recipe?.id) : 0UL;
                bool reviewedEventCraft = recipe != null &&
                    TavernEventReportPolicy.IsReviewedAutomaticCraft(recipe.id, recipe.is_auto);
                if (recipe == null || (!RecipeTakesMaterials(recipe) && !reviewedEventCraft))
                {
                    if (isCurrent != null && !isCurrent()) return;
                    startedHere.Remove(uniqueId);
                    if (IsHost) jobPayers.Remove(uniqueId);
                    return;
                }

                // These automatic event recipes have no player-owned item custody, but their accepted start still names
                // the actor and operation that may spend the single native completion witness.
                if (reviewedEventCraft)
                {
                    if (IsHost && nativeStart?.StartByPlayer == true && nativeStart.ActorSteamId == LocalSteamId &&
                        hostOperation != 0UL && (isCurrent == null || isCurrent()))
                    {
                        uint eventRevision = stationLeaseRevisions.TryGetValue(uniqueId, out uint knownRevision)
                            ? knownRevision : 0U;
                        RecordJobPayer(uniqueId, LocalSteamId, recipe.id, eventRevision, hostOperation);
                        TavernSettlementLive.NoteAcceptedEventStart(LocalSteamId, uniqueId, recipe.id, hostOperation,
                            TavernSettlementLive.HostCommandNowSeconds());
                    }
                    else if (IsHost)
                        jobPayers.Remove(uniqueId);

                    if (!RecipeTakesMaterials(recipe))
                    {
                        if (isCurrent != null && !isCurrent()) return;
                        startedHere.Remove(uniqueId);
                        return;
                    }
                }
                uint revision = IsHost
                    ? (stationLeaseRevisions.TryGetValue(uniqueId, out uint hostRevision) ? hostRevision : 0U)
                    : (clientStationLeases.TryGetValue(uniqueId, out ClientLease lease) ? lease.Revision : 0U);
                var used = StartUsedItemsField?.GetValue(craft) as List<Item>;
                if (isCurrent != null && !isCurrent()) return;
                bool personal = false;
                if (IsHost)
                {
                    personal = !HasAutonomousProduction(craft) && IsLocalPlayerCraft(craft) &&
                        ShouldArbitrateStation(craft, recipe);
                    if (isCurrent != null && !isCurrent()) return;
                }
                if (used != null && used.Count > 0 && (startedHere.ContainsKey(uniqueId) || startedHere.Count < MaxStartedHere))
                    startedHere[uniqueId] = new StartedJob { RecipeId = recipe.id, Used = used, LeaseRevision = revision };
                else startedHere.Remove(uniqueId);

                if (!IsHost) return;
                if (reviewedEventCraft && nativeStart?.StartByPlayer == true &&
                    nativeStart.ActorSteamId == LocalSteamId && hostOperation != 0UL)
                {
                    RecordJobPayer(uniqueId, LocalSteamId, recipe.id, revision, hostOperation);
                    if (used != null && used.Count > 0)
                        RecordStationCustody(craft, recipe, used);
                }
                else if (personal)
                {
                    RecordJobPayer(uniqueId, LocalSteamId, recipe.id, revision, hostOperation);
                    RecordHostCustody(craft, uniqueId, recipe, used);
                }
                else
                {
                    jobPayers.Remove(uniqueId);
                    // K-Q4: an automatic or worker start with no personal actor is paid by its station.
                    if (CraftStationCustody.StartRecordApplies(personal, recipe.is_auto, craft.HasLinkedWorker(),
                            IsDynamicMobCraft(craft)))
                    {
                        // The host remembers that its own start began this job, for a guest's removal of the station: the custody
                        // receipt below proves it only when a custody set is bound and the start was recorded.
                        NoteHostStationJob(uniqueId, recipe.id);
                        RecordStationCustody(craft, recipe, used);
                    }
                    else ForgetHostStationJob(uniqueId);
                }
            }
            catch (Exception) { }
        }

        // Phase B STORY-03 (B4): the host's own start gets an operation id from the host's allocator, bound to the host as payer.
        // Without a session sequence, a name, or room in the ledger, the job has none and continuing players send no completion.
        private ulong MintHostJobOperation(long uniqueId, string craftId)
        {
            ulong operationId = 0UL;
            if (string.IsNullOrEmpty(craftId) || retainedCraftSequences == null ||
                !retainedCraftSequences.AuthorityIds.TryAllocateOperation(out operationId) ||
                !startOperations.Bind(LocalSteamId, operationId, uniqueId, craftId))
                operationId = 0UL;
            RememberJobOperation(uniqueId, operationId, craftId ?? string.Empty);
            return operationId;
        }

        private void RecordJobPayer(long uniqueId, ulong payer, string recipeId, uint revision, ulong operationId = 0UL)
        {
            // A payer recorded for the station ends the host's memory of a job started without one.
            ForgetHostStationJob(uniqueId);
            if (payer == 0UL) return;
            if (!jobPayers.ContainsKey(uniqueId) && jobPayers.Count >= MaxJobPayers) PruneJobPayers();
            // Beyond the bound a new job has no recorded payer, which refuses its foreign cancels: the safe way.
            if (!jobPayers.ContainsKey(uniqueId) && jobPayers.Count >= MaxJobPayers) return;
            jobPayers[uniqueId] = new JobPayer { Payer = payer, RecipeId = recipeId, StartLeaseRevision = revision, OperationId = operationId };
        }

        // Drops the records of jobs that no longer run at their station.
        private void PruneJobPayers()
        {
            List<long> gone = null;
            foreach (KeyValuePair<long, JobPayer> pair in jobPayers)
            {
                WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(pair.Key, false);
                if (!IsCraftingRecipe(wgo?.components?.craft, pair.Value.RecipeId))
                    (gone ?? (gone = new List<long>())).Add(pair.Key);
            }
            if (gone != null) for (int i = 0; i < gone.Count; i++) jobPayers.Remove(gone[i]);
        }

        // Host: a client's accepted start claim names the payer of the job it is about to publish.
        private void RecordClientStart(long uniqueId, ulong payer, CraftDefinition recipe, ulong operationId)
        {
            if (recipe == null || (!RecipeTakesMaterials(recipe) &&
                !TavernEventReportPolicy.IsReviewedAutomaticCraft(recipe.id, recipe.is_auto)))
            {
                jobPayers.Remove(uniqueId);
                return;
            }
            stationLeaseRevisions.TryGetValue(uniqueId, out uint revision);
            RecordJobPayer(uniqueId, payer, recipe.id, revision, operationId);
        }

        // Host: whether a lease request that says it is for a cancel comes from a player who may not cancel this
        // job while its payer's materials are unsettled: the station runs a paid job of a payer other than the
        // requester, and no settlement has returned the materials.
        private bool IsUnsettledForeignCancel(long uniqueId, CraftComponent craft, ulong requester)
        {
            if (craft == null || !RecipeTakesMaterials(craft.current_craft) || !craft.is_crafting) return false;
            if (!jobPayers.TryGetValue(uniqueId, out JobPayer job) || job.RecipeId != craft.current_craft.id ||
                job.Payer == requester) return false;
            return !(settlements.TryGetValue(uniqueId, out Settlement settlement) &&
                settlement.State == SettlementState.Settled && ReferenceEquals(settlement.Job, job));
        }

        // A peer left. The jobs it paid for keep their payer on purpose: that is how the host tells a payer who is away
        // from a job nobody recorded, and the entry dies with the job (it is checked against the station) or the
        // session. The answers remembered for the peer are dropped, and a settlement that waited for it, or that it
        // was cancelling, is judged by the next settlement tick, which sees the peer is gone.
        private void ForgetSettlementsOf(ulong peer)
        {
            for (int i = settleVerdictMemos.Count - 1; i >= 0; i--)
                if (settleVerdictMemos[i].Requester == peer) settleVerdictMemos.RemoveAt(i);
            SaveCutHeldEntry<HeldSettle>[] forgotten = heldSettles.ForgetSender(peer);
            for (int i = 0; i < forgotten.Length; i++)
            {
                HeldSettle held = forgotten[i].Item;
                ForgetHeldSettleKey(held);
                // A peer that is still reachable gets the ordinary refusal; a peer that has gone is dropped.
                if (IsPeerPresent(held.Context, peer) && held.Context.IsCurrent())
                {
                    heldSettleTally.Refused++;
                    AnswerSettlement(held.Context, peer, held.RequestId, held.Identity.UniqueId,
                        CraftSettlementCodec.VerdictRate, 0U, "settlement queue released");
                }
                else heldSettleTally.Dropped++;
            }
            LogHeldSettleTally("a peer's release");
        }

        // Test seam: told the station after a restored credit has consumed its used list, inside the same step.
        internal static Action<CraftComponent> RestoredCreditObserver { get; set; }

        // WP-6 stage 1: installs the product's custody source (the product sets it once; a null value installs nothing).
        internal static Action PayerCustodyInstaller;
        private bool payerCustodyInstalled;

        private bool custodyMismatchNoted;
        private bool custodyNativeMismatchNoted;

        // WP-6 stage 2 (iv-b): the host sends the retire notices that its committed checkpoints cover, from its own tick, to the
        // payers still in this session. A notice for a payer who left is dropped. Nothing is sent outside the current session.
        private void DrainRetireNotices()
        {
            if (CraftRetireNoticeBook.Shared.ReleasedCount == 0) return;
            if (!TryCaptureCraftSessionContext(CSteamID.Nil, out CraftSnapshotContext context, authenticate: false) ||
                !context.Host || !context.IsCurrent()) return;
            List<CraftRetireNoticeBook.Notice> due = CraftRetireNoticeBook.Shared.Drain(
                payer => IsPeerPresent(context, payer));
            foreach (CraftRetireNoticeBook.Notice notice in due)
            {
                CraftRetireNoticeBook.Notice item = notice;
                SendCraftEvent(context, SubSettleRetire, bw =>
                {
                    bw.Write(item.Payer);
                    bw.Write(item.UniqueId);
                    CraftSettlementCodec.WriteOrderCustodyId(bw, item.CustodyId);
                }, () => context.IsCurrent());
            }
        }

        private void ResetSettlementState()
        {
            CraftRetireNoticeBook.Shared.Clear();
            SaveCutHeldEntry<HeldSettle>[] ended = heldSettles.Clear();
            heldSettleKeys.Clear();
            heldSettleTally.Dropped += ended.Length;
            LogHeldSettleTally("the end of the session");
            jobPayers.Clear();
            hostStationJobs.Clear();
            settlements.Clear();
            settleVerdictMemos.Clear();
            pendingSettlements.Clear();
            settlementRetryAt.Clear();
            settlementGrants.Clear();
            hostSettledActions.Clear();
            startedHere.Clear();
            settleOrders.Clear();
            appliedSettleOrders.Clear();
            startOperations.Clear();
            ResetContainerDeltaSession();
            jobOperations.Clear();
            completionIterations.Clear();
            custodyStarts.Clear();
        }
    }
}
