using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// What a lane that the route catalog has not decided does today. The value says who decides whether a member's
    /// frame changes anything, not whether that is right. Zero is not a state.
    /// </summary>
    public enum HostCommandPendingState : byte
    {
        None = 0,

        /// <summary>
        /// The frame is applied as sent. The owner left the lane open on purpose and will decide it from live logs
        /// (decisions 120 and 121, note GJ), so no gate or refusal is added before then.
        /// </summary>
        LoggedUntilLive = 1,

        /// <summary>
        /// The host's own gate decides whether the frame changes anything, and a frame it refuses changes nothing.
        /// </summary>
        HostDecided = 2,

        /// <summary>
        /// The receiver writes only the sender's own record, or its own character from the sender's own state, and
        /// no other player's or shared campaign state, except a part that waits for host evidence and that the
        /// entry's effect names.
        /// </summary>
        SenderOwnRecord = 3
    }

    /// <summary>Why the two lane ledgers do not match the route catalog. Zero is no fault.</summary>
    public enum HostCommandLaneLedgerFault : byte
    {
        None = 0,
        TableMissing = 1,
        PendingEntryMissing = 2,
        PendingLaneInvalid = 3,
        PendingNotPending = 4,
        PendingDuplicate = 5,
        PendingNotCovered = 6,
        PendingOwnerEmpty = 7,
        PendingEffectEmpty = 8,
        PendingStateInvalid = 9,
        PendingDecisionMissing = 10,
        PendingEvidenceInvalid = 11,
        RetainedEntryMissing = 12,
        RetainedTokenUnknown = 13,
        RetainedNotRetained = 14,
        RetainedDuplicate = 15,
        RetainedNotCovered = 16,
        RetainedDecisionInvalid = 17,
        RetainedGuardEmpty = 18
    }

    /// <summary>
    /// One Pending lane of the route catalog with the owner of what it changes, what an accepted frame does, and
    /// which of the three states it is in. A row is a reviewed statement about the code, so every value is fixed at
    /// construction.
    /// </summary>
    public sealed class HostCommandPendingOwner
    {
        internal HostCommandPendingOwner(
            Op legacyOp,
            bool hasSubtype,
            byte firstSubtype,
            byte lastSubtype,
            string owner,
            string effect,
            HostCommandPendingState state,
            string decision,
            string evidenceSite)
        {
            LegacyOp = legacyOp;
            HasSubtype = hasSubtype;
            FirstSubtype = firstSubtype;
            LastSubtype = lastSubtype;
            Owner = owner ?? string.Empty;
            Effect = effect ?? string.Empty;
            State = state;
            Decision = decision ?? string.Empty;
            EvidenceSite = evidenceSite ?? string.Empty;
        }

        public Op LegacyOp { get; }

        /// <summary>False when the whole opcode is the lane.</summary>
        public bool HasSubtype { get; }

        public byte FirstSubtype { get; }

        public byte LastSubtype { get; }

        /// <summary>Whose state an accepted frame changes, as a noun phrase.</summary>
        public string Owner { get; }

        /// <summary>What an accepted frame does, in one sentence.</summary>
        public string Effect { get; }

        public HostCommandPendingState State { get; }

        /// <summary>
        /// The owner decision or note that keeps the lane as it is. Required for <see cref="HostCommandPendingState.LoggedUntilLive"/>;
        /// other states may cite one.
        /// </summary>
        public string Decision { get; }

        /// <summary>
        /// The method that receives or gates the frame, as a source file relative to the product source root, a
        /// separator and the method name (the same shape as a route's source site). A test reads the file.
        /// </summary>
        public string EvidenceSite { get; }

        /// <summary>True when this entry is the one for a frame of the opcode and subtype.</summary>
        public bool Covers(Op op, byte subtype)
        {
            return op == LegacyOp &&
                (!HasSubtype || (subtype >= FirstSubtype && subtype <= LastSubtype));
        }

        internal bool IsSameLaneAs(HostCommandLaneRecord record)
        {
            return record != null &&
                record.LegacyOp == LegacyOp &&
                record.HasSubtype == HasSubtype &&
                record.FirstSubtype == FirstSubtype &&
                record.LastSubtype == LastSubtype;
        }
    }

    /// <summary>
    /// One route row that stays on its own host-checked code by owner decision B6, and the guard of that code.
    /// </summary>
    public sealed class HostCommandRetainedLane
    {
        internal HostCommandRetainedLane(string handlerToken, string decision, string guard)
        {
            HandlerToken = handlerToken ?? string.Empty;
            Decision = decision ?? string.Empty;
            Guard = guard ?? string.Empty;
        }

        /// <summary>The handler token of the route row.</summary>
        public string HandlerToken { get; }

        /// <summary>The decision that keeps the lane where it is.</summary>
        public string Decision { get; }

        /// <summary>The lane's own host-side check, in one sentence.</summary>
        public string Guard { get; }
    }

    /// <summary>
    /// The two ledgers behind the route catalog: who owns what each Pending lane changes, and why each chest,
    /// pickup, trade, build and craft lane that the catalog lists stays on its own code. The catalog records what a
    /// lane is; this file records why it was left that way, so a lane is not changed for want of knowing that.
    ///
    /// This is a declaration. Nothing consults it before a mutation, no receive path reads it, and it adds no gate,
    /// refusal or behaviour. The one reader is the catalog's own Validate, which the host's start-up line runs when
    /// its first session begins and which must find both ledgers exactly equal to the catalog.
    /// </summary>
    public static class HostCommandLaneLedger
    {
        /// <summary>The owner decision (2026-11-23) that keeps the retained lanes on their own code.</summary>
        public const string RetainedDecision = "B6 2026-11-23";

        /// <summary>Upper bound of either table and of the text fields; a larger value is a mistake, not growth.</summary>
        public const int MaximumEntries = 64;

        public const int MaximumTextLength = 320;

        public const int MaximumDecisionLength = 32;

        private const string NoteGj = "note GJ";
        private const string Decision120 = "decision 120";
        private const string Decision121 = "decision 121";

        private const HostCommandPendingState Logged = HostCommandPendingState.LoggedUntilLive;
        private const HostCommandPendingState HostDecided = HostCommandPendingState.HostDecided;
        private const HostCommandPendingState SenderOwn = HostCommandPendingState.SenderOwnRecord;

        private static readonly HostCommandPendingOwner[] PendingTable =
        {
            // The two zone lanes that the owner kept open (note GJ): any admitted roster peer's frame is applied.
            Sub(Op.ZoneNavSync, 1, 1,
                "the campaign's known world zones",
                "Adds the zone id the sender names to the known zones on the host and on each client; only the roster, sequence and envelope checks gate it.",
                Logged, NoteGj, "Multiplayer/World/ZoneNavSync.Events.cs#ApplyZoneDiscovery"),
            Sub(Op.ZoneNavSync, 3, 3,
                "the campaign's world zone enable flags",
                "Enables or disables the world zone the sender names on the host and on each client, with no owner or reach check; members send it for their own zone changes.",
                Logged, NoteGj, "Multiplayer/World/ZoneNavSync.Events.cs#ApplyZoneEnabledEvent"),
            Sub(Op.ZoneNavSync, 4, 4,
                "the receiver's own character",
                "Writes the sender's teleport lock onto the receiver's own character, and only when the sender is in that character's scene.",
                SenderOwn, "decision 86", "Multiplayer/World/ZoneNavSync.Events.cs#ApplyTeleportEvent"),
            Sub(Op.ZoneNavSync, 6, 6,
                "the host's GD point state",
                "The host alone applies a member's GD point switch, only from an admitted member within reach of the point, and relays the result.",
                HostDecided, string.Empty, "Multiplayer/World/ZoneNavSync.Events.cs#GDPointRequestAdmitted"),

            Sub(Op.QuestSync, 2, 3,
                "the campaign's known NPC list",
                "Adds or removes the NPC id the sender names on the host and on each client; only the roster, sequence and session checks gate it.",
                Logged, NoteGj, "Multiplayer/Progression/QuestSync.cs#HandleMetNpc"),

            Sub(Op.SpawnSync, 2, 2,
                "the host's story object placement",
                "The host places the story object a member names, with no ownership check when the member holds no NPC visual authority; the sender is observed, not enforced.",
                Logged, Decision120, "Multiplayer/World/SpawnSync.cs#HandleFlowPlacementRequest"),
            Sub(Op.SpawnSync, 4, 4,
                "the host's world object table",
                "The host replaces the object a member names by unique id with the object the member serializes; the session guard and the install check do not look at ownership, and the replacement is observed, not enforced.",
                Logged, Decision120, "Multiplayer/World/SpawnSync.cs#HandleWgoReplaceRequest"),
            Sub(Op.SpawnSync, 11, 11,
                "the host's cutscene actors",
                "The host takes a cutscene actor spawn only from a member that holds NPC visual authority; that member may overwrite an object the host holds, which is observed, not enforced.",
                HostDecided, string.Empty, "Multiplayer/World/SpawnSync.cs#HandleCutsceneActorSpawnRequest"),
            Sub(Op.SpawnSync, 15, 15,
                "the host's queued interaction events",
                "The host rewrites the queued interaction events of the object a member names, found by unique id, tag or nearest object id, with no ownership check; the rewrite is observed, not enforced.",
                Logged, Decision120, "Multiplayer/World/SpawnSync.cs#HandleInteractionEventsRequest"),

            Sub(Op.CombatSync, 0, 0,
                "the hit points of ordinary world objects",
                "Sets the hit points of the ordinary object the sender names, capped at its maximum for a member; an absolute value is refused only for shared mobs and shared work objects.",
                Logged, Decision121, "Multiplayer/Gameplay/CombatSync.cs#HandleWgoHpChange"),
            Sub(Op.CombatSync, 2, 2,
                "the sender's own drop",
                "Creates a drop only under a net id that names the sender as its producer, for an item whose worker identities match the producer's own item document; the item is not checked against the sender's inventory, and any player may collect the drop.",
                SenderOwn, string.Empty, "Multiplayer/Gameplay/CombatSync.DropCreate.cs#HandleDropCreate"),
            Sub(Op.CombatSync, 3, 3,
                "the host's drop table",
                "On the host a member collects a drop only with its claim on that drop, or for an exact tracked carry-class item with no claim; a member takes the frame only from the lobby owner.",
                HostDecided, string.Empty, "Multiplayer/Gameplay/CombatSync.cs#HandleDropCollect"),
            Sub(Op.CombatSync, 4, 5,
                "the durability and progress of world objects",
                "Sets the durability or the progress of the object the sender names, with no owner or producer check; progress is clamped only by the work indicator.",
                Logged, Decision121, "Multiplayer/Gameplay/CombatSync.cs#HandleWgoDurabilityChange"),
            Sub(Op.CombatSync, 7, 7,
                "the hit points of ordinary world objects",
                "The first admitted claim per object state zeroes the hit points of the ordinary object named by unique id and object id; there is no owner or reach check.",
                Logged, Decision121, "Multiplayer/Gameplay/CombatSync.cs#HandleWgoDeathAnimation"),
            Sub(Op.CombatSync, 8, 8,
                "the position of tracked drops",
                "Moves the tracked drop the sender names by its net id, with no owner check.",
                Logged, Decision121, "Multiplayer/Gameplay/CombatSync.cs#HandleDropPosition"),
            Sub(Op.CombatSync, 10, 10,
                "the host's story spawners",
                "The host acts only for a remote player that holds NPC visual authority, for a tutorial spawner while the tutorial is active and with a per-origin sequence; it destroys that spawner's mobs and reactivates it.",
                HostDecided, string.Empty, "Multiplayer/Gameplay/CombatSync.Spawners.cs#HandleStorySpawner"),

            Sub(Op.CraftSync, 0, 0,
                "the host's craft state of a station",
                "On the host an entry of a craft snapshot is applied only for a station whose craft authority the sender holds; a member takes the snapshot only from the host.",
                HostDecided, string.Empty, "Multiplayer/Gameplay/CraftSync.Preparation.cs#TryPrepareCraftBatch"),

            Whole(Op.CutsceneComplete,
                "the sender's retained cutscene session",
                "The receiver ends only the retained session the sender started and applies the completion to its own character; the Gerry campaign effect applies only after host evidence.",
                SenderOwn, string.Empty, "Patches/Online/Progression/CutsceneSyncPatches.cs#OnCutsceneCompleteReceived"),
            Whole(Op.CutsceneSync,
                "the sender's retained cutscene session",
                "The receiver keeps a retained session for the sender's own actor and replays the cutscene on its own character; the Gerry campaign effect needs host evidence on the host, or a frame from the lobby owner on a client.",
                SenderOwn, string.Empty, "Patches/Online/Progression/CutsceneSyncPatches.cs#OnCutsceneSyncReceived"),
            Whole(Op.NpcInteraction,
                "the sender's own NPC interaction",
                "A frame is admitted only when its claimed owner is the sender, or the sender is the current host; the host decides a Donkey request itself.",
                SenderOwn, string.Empty, "Patches/Online/World/NpcInteractionSyncPatches.cs#OnRemoteNpcInteraction"),
            Whole(Op.PlayerIdentificationColor,
                "the sender's own colour entry",
                "A member's claim changes only that peer's own colour entry, and the host refuses a hue that another character holds.",
                SenderOwn, string.Empty, "Multiplayer/Players/PlayerIdentificationColorSync.cs#HandleClaim"),
            Whole(Op.StateBaseline,
                "the sending member's own baseline record",
                "A host takes a member's report only against that member's own pending request, and the receipt writes only that member's record.",
                SenderOwn, string.Empty, "Network/Session/OnlineCoopManager.StateBaselines.cs#OnStateBaselineReceived"),

            Sub(Op.PlayerTrade, 0, 0,
                "the host's trade table",
                "The host admits a trade request only for an admitted member, a party the policy allows, a new history ID, and no busy or sleeping player.",
                HostDecided, string.Empty, "Multiplayer/Gameplay/PlayerTradeManager.cs#HostHandleRequest"),
            Sub(Op.PlayerTrade, 2, 3,
                "the host's trade table",
                "The host takes an acceptance or a decline only from the invitee of the trade.",
                HostDecided, string.Empty, "Multiplayer/Gameplay/PlayerTradeManager.cs#HostHandleAccept"),
            Sub(Op.PlayerTrade, 5, 5,
                "the host's trade table",
                "The host takes an offer only from a party of a begun trade who is not ready, at a newer offer revision; it records that side's offer, clears both sides' readiness and relays the offer to the partner.",
                HostDecided, string.Empty, "Multiplayer/Gameplay/PlayerTradeManager.cs#HostHandleOffer"),
            Sub(Op.PlayerTrade, 7, 7,
                "the host's trade table",
                "The host takes a cancel only from a party of the trade; a committed trade replays its frozen decision, and an uncommitted cancellation records the terminal decision and returns the escrow.",
                HostDecided, string.Empty, "Multiplayer/Gameplay/PlayerTradeManager.cs#HostHandleCancel"),
            Sub(Op.PlayerTrade, 10, 10,
                "the sender's own in-transit cancellation window",
                "The host clears only the sender's own in-transit cancellation window, for the same session and binding.",
                SenderOwn, string.Empty, "Multiplayer/Gameplay/PlayerTradeManager.cs#HostHandleCancelSettled"),
        };

        private static readonly HostCommandRetainedLane[] RetainedTable =
        {
            Retained("inventory.chest-move:v1",
                "The host admits a move only against the container revision and token the sender saw, and remembers operation identifiers in a table of its own."),
            Retained("drop.collect:v1",
                "A claim is queued and decided once per host tick, the contenders of one drop are ranked by the shared tie-break, and the lane keeps its own request, result and claim table."),
            Retained("drop.claim-decline:v1",
                "The host releases only the sender's own grant, for the attempt and the canonical ids the sender names, and records the release before it retires the grant."),
            Retained("debug.give:v1",
                "The host refuses unless its EnableCheats is on and the sender and the target are current members; the row is the cheat grant, classed with pickups."),
            Retained("build.place:v1",
                "The host creates a building only from the reservation it approved for that builder and operation, refuses a placement with no matching reservation, and records each refusal before it answers (a record that fails is logged and the refusal is still answered)."),
            Retained("build.intent:v1",
                "The host runs ordered checks (admitted actor, placeable recipe, zone, free footprint, room), reserves the footprint for a bounded time, and records the reservation before it answers."),
            Retained("craft.complete:v1",
                "A completion is accepted only from the station's holder under the lease revision it names."),
            Retained("craft.settlement:v1",
                "The host judges the job, the operation and the recorded payer, holds the station for the canceller, orders the payer to take its materials back, and answers a refusal with a verdict that changes nothing."),
            Retained("craft.container-delta:v1",
                "The host checks the session and the sender, answers a repeated key from its once-only record, checks the request against its job and lease ledger, and applies every entry or none."),
            Retained("trade.readiness:v1",
                "Consent needs a newer per-side sequence and the exact pair of offer revisions."),
            Retained("trade.commit:v1",
                "The host issues the commit for the exact pair of offer revisions both sides consented to, takes each acknowledgement only from a party of that trade, and ends the trade when both have acknowledged."),
        };

        /// <summary>Every Pending lane's owner, effect and state, in table order.</summary>
        public static readonly IReadOnlyList<HostCommandPendingOwner> PendingOwners = Array.AsReadOnly(PendingTable);

        /// <summary>Every retained lane with its decision and guard, in table order.</summary>
        public static readonly IReadOnlyList<HostCommandRetainedLane> RetainedLanes = Array.AsReadOnly(RetainedTable);

        /// <summary>The entry for a frame, or null when no Pending lane covers it.</summary>
        public static HostCommandPendingOwner FindPending(Op op, byte subtype)
        {
            for (int i = 0; i < PendingTable.Length; i++)
            {
                if (PendingTable[i].Covers(op, subtype))
                    return PendingTable[i];
            }

            return null;
        }

        /// <summary>The entry for a handler token, or null. The comparison is ordinal and exact.</summary>
        public static HostCommandRetainedLane FindRetained(string handlerToken)
        {
            if (string.IsNullOrEmpty(handlerToken))
                return null;

            for (int i = 0; i < RetainedTable.Length; i++)
            {
                if (string.Equals(RetainedTable[i].HandlerToken, handlerToken, StringComparison.Ordinal))
                    return RetainedTable[i];
            }

            return null;
        }

        /// <summary>
        /// True for the five families that decision B6 keeps on their own host-checked code: chests, pickups,
        /// trades, building and crafting.
        /// </summary>
        public static bool IsRetainedFamily(HostCommandFamily family)
        {
            return family == HostCommandFamily.Chest ||
                family == HostCommandFamily.Pickup ||
                family == HostCommandFamily.Trade ||
                family == HostCommandFamily.Build ||
                family == HostCommandFamily.Craft;
        }

        /// <summary>
        /// True when a row is one the retained ledger must list: its family is one of the five and it still runs on
        /// its own code. A row that already runs as a validated host command has nothing to retain.
        /// </summary>
        public static bool MustBeRetained(HostCommandRoute route)
        {
            return route != null &&
                IsRetainedFamily(route.Family) &&
                route.Adoption != HostCommandAdoption.ValidatedHostCommand;
        }

        /// <summary>The counts of both tables, for the test that pins them.</summary>
        public static string Describe()
        {
            int logged = 0, hostDecided = 0, senderOwn = 0;
            for (int i = 0; i < PendingTable.Length; i++)
            {
                switch (PendingTable[i].State)
                {
                    case HostCommandPendingState.LoggedUntilLive:
                        logged++;
                        break;
                    case HostCommandPendingState.HostDecided:
                        hostDecided++;
                        break;
                    case HostCommandPendingState.SenderOwnRecord:
                        senderOwn++;
                        break;
                }
            }

            return "pending_owners=" + PendingTable.Length +
                " logged_until_live=" + logged +
                " host_decided=" + hostDecided +
                " sender_own_record=" + senderOwn +
                " retained=" + RetainedTable.Length;
        }

        /// <summary>
        /// True when the shipped ledgers match the given catalog tables exactly. The first violation is reported by
        /// its code and the entry's position only.
        /// </summary>
        public static bool Validate(
            IReadOnlyList<HostCommandRoute> routes,
            IReadOnlyList<HostCommandLaneRecord> records,
            out string firstViolation)
        {
            return Validate(routes, records, PendingTable, RetainedTable, out firstViolation);
        }

        internal static bool Validate(
            IReadOnlyList<HostCommandRoute> routes,
            IReadOnlyList<HostCommandLaneRecord> records,
            IReadOnlyList<HostCommandPendingOwner> pending,
            IReadOnlyList<HostCommandRetainedLane> retained,
            out string firstViolation)
        {
            if (ValidateLedgers(routes, records, pending, retained, out HostCommandLaneLedgerFault fault, out int entry))
            {
                firstViolation = string.Empty;
                return true;
            }

            firstViolation = GetDiagnosticCode(fault) + " entry=" + entry;
            return false;
        }

        /// <summary>
        /// Checks both ledgers against the catalog. Pending: every entry is well formed, names exactly one
        /// Pending record of the catalog, and every Pending record has exactly one entry. Retained: every entry
        /// names a row that must be retained, once, with the decision and a guard, and every row that must be
        /// retained has an entry. Nothing here reads source; whether the text is true of the code is the suite's job.
        /// </summary>
        internal static bool ValidateLedgers(
            IReadOnlyList<HostCommandRoute> routes,
            IReadOnlyList<HostCommandLaneRecord> records,
            IReadOnlyList<HostCommandPendingOwner> pending,
            IReadOnlyList<HostCommandRetainedLane> retained,
            out HostCommandLaneLedgerFault fault,
            out int entry)
        {
            entry = -1;
            if (routes == null || records == null || pending == null || retained == null ||
                pending.Count > MaximumEntries || retained.Count > MaximumEntries)
            {
                fault = HostCommandLaneLedgerFault.TableMissing;
                return false;
            }

            for (int i = 0; i < pending.Count; i++)
            {
                entry = i;
                fault = ValidatePendingEntry(pending[i], records, pending, i);
                if (fault != HostCommandLaneLedgerFault.None)
                    return false;
            }

            for (int r = 0; r < records.Count; r++)
            {
                HostCommandLaneRecord record = records[r];
                if (record == null || record.Disposition != HostCommandLaneDisposition.PendingDecision)
                    continue;

                int found = 0;
                for (int i = 0; i < pending.Count; i++)
                {
                    if (pending[i].IsSameLaneAs(record))
                        found++;
                }

                if (found != 1)
                {
                    entry = r;
                    fault = HostCommandLaneLedgerFault.PendingNotCovered;
                    return false;
                }
            }

            for (int i = 0; i < retained.Count; i++)
            {
                entry = i;
                fault = ValidateRetainedEntry(retained[i], routes, retained, i);
                if (fault != HostCommandLaneLedgerFault.None)
                    return false;
            }

            for (int r = 0; r < routes.Count; r++)
            {
                if (!MustBeRetained(routes[r]))
                    continue;

                bool listed = false;
                for (int i = 0; i < retained.Count; i++)
                {
                    listed |= string.Equals(retained[i].HandlerToken, routes[r].HandlerToken, StringComparison.Ordinal);
                }

                if (!listed)
                {
                    entry = r;
                    fault = HostCommandLaneLedgerFault.RetainedNotCovered;
                    return false;
                }
            }

            entry = -1;
            fault = HostCommandLaneLedgerFault.None;
            return true;
        }

        /// <summary>Stable code for a fault. It never contains text from an entry.</summary>
        public static string GetDiagnosticCode(HostCommandLaneLedgerFault fault)
        {
            switch (fault)
            {
                case HostCommandLaneLedgerFault.None:
                    return "host_command_lane_ledger.ok";
                case HostCommandLaneLedgerFault.TableMissing:
                    return "host_command_lane_ledger.table_missing";
                case HostCommandLaneLedgerFault.PendingEntryMissing:
                    return "host_command_lane_ledger.pending_entry_missing";
                case HostCommandLaneLedgerFault.PendingLaneInvalid:
                    return "host_command_lane_ledger.pending_lane_invalid";
                case HostCommandLaneLedgerFault.PendingNotPending:
                    return "host_command_lane_ledger.pending_not_pending";
                case HostCommandLaneLedgerFault.PendingDuplicate:
                    return "host_command_lane_ledger.pending_duplicate";
                case HostCommandLaneLedgerFault.PendingNotCovered:
                    return "host_command_lane_ledger.pending_not_covered";
                case HostCommandLaneLedgerFault.PendingOwnerEmpty:
                    return "host_command_lane_ledger.pending_owner_empty";
                case HostCommandLaneLedgerFault.PendingEffectEmpty:
                    return "host_command_lane_ledger.pending_effect_empty";
                case HostCommandLaneLedgerFault.PendingStateInvalid:
                    return "host_command_lane_ledger.pending_state_invalid";
                case HostCommandLaneLedgerFault.PendingDecisionMissing:
                    return "host_command_lane_ledger.pending_decision_missing";
                case HostCommandLaneLedgerFault.PendingEvidenceInvalid:
                    return "host_command_lane_ledger.pending_evidence_invalid";
                case HostCommandLaneLedgerFault.RetainedEntryMissing:
                    return "host_command_lane_ledger.retained_entry_missing";
                case HostCommandLaneLedgerFault.RetainedTokenUnknown:
                    return "host_command_lane_ledger.retained_token_unknown";
                case HostCommandLaneLedgerFault.RetainedNotRetained:
                    return "host_command_lane_ledger.retained_not_retained";
                case HostCommandLaneLedgerFault.RetainedDuplicate:
                    return "host_command_lane_ledger.retained_duplicate";
                case HostCommandLaneLedgerFault.RetainedNotCovered:
                    return "host_command_lane_ledger.retained_not_covered";
                case HostCommandLaneLedgerFault.RetainedDecisionInvalid:
                    return "host_command_lane_ledger.retained_decision_invalid";
                case HostCommandLaneLedgerFault.RetainedGuardEmpty:
                    return "host_command_lane_ledger.retained_guard_empty";
                default:
                    return "host_command_lane_ledger.unknown";
            }
        }

        private static HostCommandLaneLedgerFault ValidatePendingEntry(
            HostCommandPendingOwner item,
            IReadOnlyList<HostCommandLaneRecord> records,
            IReadOnlyList<HostCommandPendingOwner> all,
            int position)
        {
            if (item == null)
                return HostCommandLaneLedgerFault.PendingEntryMissing;
            if ((byte)item.LegacyOp == 0 ||
                (item.HasSubtype
                    ? item.FirstSubtype > item.LastSubtype
                    : item.FirstSubtype != 0 || item.LastSubtype != 0))
            {
                return HostCommandLaneLedgerFault.PendingLaneInvalid;
            }

            // The lane is a Pending record of the catalog, exactly. A record that is not Pending, or that does
            // not exist, or that spans other subtypes, is not this entry's lane.
            bool pendingRecord = false;
            for (int r = 0; r < records.Count; r++)
            {
                if (records[r] != null && item.IsSameLaneAs(records[r]))
                {
                    pendingRecord = records[r].Disposition == HostCommandLaneDisposition.PendingDecision;
                    break;
                }
            }

            if (!pendingRecord)
                return HostCommandLaneLedgerFault.PendingNotPending;

            for (int earlier = 0; earlier < position; earlier++)
            {
                if (all[earlier] != null && all[earlier].IsSameLaneAs(ToRecord(item)))
                    return HostCommandLaneLedgerFault.PendingDuplicate;
            }

            if (!IsText(item.Owner))
                return HostCommandLaneLedgerFault.PendingOwnerEmpty;
            if (!IsText(item.Effect))
                return HostCommandLaneLedgerFault.PendingEffectEmpty;
            if (item.State != HostCommandPendingState.LoggedUntilLive &&
                item.State != HostCommandPendingState.HostDecided &&
                item.State != HostCommandPendingState.SenderOwnRecord)
            {
                return HostCommandLaneLedgerFault.PendingStateInvalid;
            }

            if (item.Decision.Length > MaximumDecisionLength ||
                (item.State == HostCommandPendingState.LoggedUntilLive && !IsDecisionCitation(item.Decision)))
            {
                return HostCommandLaneLedgerFault.PendingDecisionMissing;
            }

            return HostCommandRouteCatalog.IsSourceSite(item.EvidenceSite)
                ? HostCommandLaneLedgerFault.None
                : HostCommandLaneLedgerFault.PendingEvidenceInvalid;
        }

        private static HostCommandLaneLedgerFault ValidateRetainedEntry(
            HostCommandRetainedLane item,
            IReadOnlyList<HostCommandRoute> routes,
            IReadOnlyList<HostCommandRetainedLane> all,
            int position)
        {
            if (item == null)
                return HostCommandLaneLedgerFault.RetainedEntryMissing;

            HostCommandRoute row = null;
            for (int r = 0; r < routes.Count; r++)
            {
                if (routes[r] != null &&
                    string.Equals(routes[r].HandlerToken, item.HandlerToken, StringComparison.Ordinal))
                {
                    row = routes[r];
                    break;
                }
            }

            if (row == null)
                return HostCommandLaneLedgerFault.RetainedTokenUnknown;
            if (!MustBeRetained(row))
                return HostCommandLaneLedgerFault.RetainedNotRetained;

            for (int earlier = 0; earlier < position; earlier++)
            {
                if (all[earlier] != null &&
                    string.Equals(all[earlier].HandlerToken, item.HandlerToken, StringComparison.Ordinal))
                {
                    return HostCommandLaneLedgerFault.RetainedDuplicate;
                }
            }

            if (!string.Equals(item.Decision, RetainedDecision, StringComparison.Ordinal))
                return HostCommandLaneLedgerFault.RetainedDecisionInvalid;

            return IsText(item.Guard)
                ? HostCommandLaneLedgerFault.None
                : HostCommandLaneLedgerFault.RetainedGuardEmpty;
        }

        private static HostCommandLaneRecord ToRecord(HostCommandPendingOwner item)
        {
            return new HostCommandLaneRecord(item.LegacyOp, item.HasSubtype, item.FirstSubtype, item.LastSubtype,
                HostCommandLaneDisposition.PendingDecision, string.Empty);
        }

        /// <summary>A non-blank text of at most <see cref="MaximumTextLength"/> characters.</summary>
        private static bool IsText(string value)
        {
            return !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumTextLength;
        }

        /// <summary>
        /// A decision or note citation: "decision" or "note" and one identifier, in letters, digits and one space.
        /// </summary>
        private static bool IsDecisionCitation(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaximumDecisionLength)
                return false;

            int space = value.IndexOf(' ');
            if (space <= 0 || space == value.Length - 1 || value.IndexOf(' ', space + 1) >= 0)
                return false;

            string kind = value.Substring(0, space);
            if (!string.Equals(kind, "decision", StringComparison.Ordinal) &&
                !string.Equals(kind, "note", StringComparison.Ordinal))
            {
                return false;
            }

            for (int i = space + 1; i < value.Length; i++)
            {
                char c = value[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')))
                    return false;
            }

            return true;
        }

        private static HostCommandPendingOwner Sub(
            Op legacyOp,
            byte firstSubtype,
            byte lastSubtype,
            string owner,
            string effect,
            HostCommandPendingState state,
            string decision,
            string evidenceSite)
        {
            return new HostCommandPendingOwner(legacyOp, true, firstSubtype, lastSubtype, owner, effect, state,
                decision, evidenceSite);
        }

        private static HostCommandPendingOwner Whole(
            Op legacyOp,
            string owner,
            string effect,
            HostCommandPendingState state,
            string decision,
            string evidenceSite)
        {
            return new HostCommandPendingOwner(legacyOp, false, 0, 0, owner, effect, state, decision, evidenceSite);
        }

        private static HostCommandRetainedLane Retained(string handlerToken, string guard)
        {
            return new HostCommandRetainedLane(handlerToken, RetainedDecision, guard);
        }
    }
}
