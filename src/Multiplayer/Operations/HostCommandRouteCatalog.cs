using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// How a legacy lane decides whose mutation of shared state counts today.
    /// The model describes the lane as it runs now, not the model a host
    /// command would give it. Zero is not a model.
    /// </summary>
    public enum HostCommandAuthorityModel : byte
    {
        None = 0,

        /// <summary>
        /// The sender applies its own effect and tells everyone; each
        /// observer applies what it was told. No peer decides.
        /// </summary>
        PeerBroadcast = 1,

        /// <summary>
        /// A member asks, the host decides and applies, and the outcome
        /// returns as a typed result or as the host's canonical state.
        /// </summary>
        HostRequestResult = 2,

        /// <summary>
        /// The host grants one player the exclusive use of a resource for a
        /// bounded time, and that player mutates under the grant.
        /// </summary>
        HostLease = 3,

        /// <summary>
        /// A member reports an effect it produced; the host checks the report
        /// and publishes the canonical form of it.
        /// </summary>
        HostCanonicalize = 4
    }

    /// <summary>
    /// How far a legacy lane has moved toward the universal host command.
    /// The values are ordered, so a row can only be promoted by an edit that
    /// names the stronger status. Zero is not a status.
    /// </summary>
    public enum HostCommandAdoption : byte
    {
        None = 0,

        /// <summary>
        /// Nothing on the lane lets the host refuse the sender's effect: the
        /// sender has already applied it, and the lane carries no answer that
        /// could deny it.
        /// </summary>
        LegacyUnvalidated = 1,

        /// <summary>
        /// A host decision gates the mutation, built from identifiers,
        /// revisions and duplicate tables private to the lane, and contenders
        /// are served in the order their messages arrived. With no resource mode it is a host decision
        /// on a request that holds no contended resource; the host alone decides it.
        /// </summary>
        FeatureLocalArbitration = 2,

        /// <summary>
        /// The lane still keeps its own request and result, but contenders
        /// for one resource are ordered by the shared host-command tie-break
        /// or resolved by the shared arbiter instead of by arrival.
        /// </summary>
        SharedArbitration = 3,

        /// <summary>
        /// The mutation runs as a registered host-command handler behind the
        /// dispatcher and the receipt gate, stamped with the session heads.
        /// </summary>
        ValidatedHostCommand = 4
    }

    /// <summary>Why a route table is not a usable inventory.</summary>
    public enum HostCommandRouteFault : byte
    {
        None = 0,
        TableEmpty = 1,
        CapacityExceeded = 2,
        RowMissing = 3,
        HandlerTokenInvalid = 4,
        HandlerTokenDuplicate = 5,
        FamilyInvalid = 6,
        LegacyOpInvalid = 7,
        SubtypeRangeInvalid = 8,
        LaneOverlap = 9,
        ModelInvalid = 10,
        ResourceModeInvalid = 11,
        AdoptionInvalid = 12,
        AdoptionInconsistent = 13,
        SourceSiteInvalid = 14,
        IntentPolicyInvalid = 15,
        CustodyClassInvalid = 16
    }

    /// <summary>
    /// One legacy lane through which a member's action reaches shared state:
    /// the code-owned token a host command for it would be registered under,
    /// the opcode and lane discriminators that carry it today, how the lane
    /// decides, how it excludes concurrent actions, how far it has adopted
    /// the shared path, the intent policy and custody class its host command
    /// route declares, and the method that receives it. A row is a reviewed
    /// statement about the code, so every value is fixed at construction.
    /// </summary>
    public sealed class HostCommandRoute
    {
        internal const char SourceSiteSeparator = '#';

        internal HostCommandRoute(
            string handlerToken,
            HostCommandFamily family,
            Op legacyOp,
            bool hasSubtype,
            byte firstSubtype,
            byte lastSubtype,
            HostCommandAuthorityModel model,
            HostCommandResourceMode resourceMode,
            HostCommandAdoption adoption,
            HostCommandIntentPolicy intentPolicy,
            HostCommandCustodyClass custodyClass,
            string sourceSite,
            bool tokenDiscriminated = false)
        {
            HandlerToken = handlerToken ?? string.Empty;
            TokenDiscriminated = tokenDiscriminated;
            Family = family;
            LegacyOp = legacyOp;
            HasSubtype = hasSubtype;
            FirstSubtype = firstSubtype;
            LastSubtype = lastSubtype;
            Model = model;
            ResourceMode = resourceMode;
            Adoption = adoption;
            IntentPolicy = intentPolicy;
            CustodyClass = custodyClass;
            SourceSite = sourceSite ?? string.Empty;
        }

        /// <summary>The canonical handler token of the route.</summary>
        public string HandlerToken { get; }

        public HostCommandFamily Family { get; }

        /// <summary>The existing opcode that carries the lane.</summary>
        public Op LegacyOp { get; }

        /// <summary>
        /// False when the whole opcode is the lane. Zero is a real
        /// discriminator on several opcodes, so a range of zero to zero
        /// cannot stand for "none".
        /// </summary>
        public bool HasSubtype { get; }

        /// <summary>
        /// The lane's own discriminator values on that opcode, inclusive.
        /// They are the values the lane's codec names, wherever it writes
        /// them, and not a position in the payload.
        /// </summary>
        public byte FirstSubtype { get; }

        public byte LastSubtype { get; }

        public HostCommandAuthorityModel Model { get; }

        /// <summary>
        /// How the lane's own arbitration excludes concurrent actions today.
        /// None exactly when the lane arbitrates nothing.
        /// </summary>
        public HostCommandResourceMode ResourceMode { get; }

        public HostCommandAdoption Adoption { get; }

        /// <summary>
        /// Whether the host command route for this lane requires or forbids a
        /// semantic intent ID. Every row states it. The station lease is the
        /// first Required row (decision W, Q7); every other row says Forbidden.
        /// </summary>
        public HostCommandIntentPolicy IntentPolicy { get; }

        /// <summary>
        /// Whether that route keeps its receipts for the session or journals
        /// them on disk. Every row states it; until custody journals exist
        /// every row says SessionOnly.
        /// </summary>
        public HostCommandCustodyClass CustodyClass { get; }

        /// <summary>
        /// The method that receives the lane, as a source file relative to
        /// the product source root, a separator and the method name. A test
        /// reads the file, so a renamed or moved handler fails the suite
        /// instead of leaving the row pointing at nothing.
        /// </summary>
        public string SourceSite { get; }

        /// <summary>
        /// True when the row claims the host-command request opcode by its own
        /// handler token instead of the whole opcode. Such a row has no
        /// subtype range. Two such rows on that opcode never overlap, because
        /// a frame names its handler token in its payload; the same token
        /// twice is a duplicate.
        /// </summary>
        public bool TokenDiscriminated { get; }

        /// <summary>The file part of <see cref="SourceSite"/>.</summary>
        public string SourceFile
        {
            get
            {
                int separator = SourceSite.IndexOf(SourceSiteSeparator);
                return separator < 0 ? string.Empty : SourceSite.Substring(0, separator);
            }
        }

        /// <summary>The method part of <see cref="SourceSite"/>.</summary>
        public string SourceMember
        {
            get
            {
                int separator = SourceSite.IndexOf(SourceSiteSeparator);
                return separator < 0 ? string.Empty : SourceSite.Substring(separator + 1);
            }
        }

        /// <summary>True when this row is the lane a frame travels on.</summary>
        public bool Carries(Op op, byte subtype)
        {
            return op == LegacyOp &&
                (!HasSubtype || (subtype >= FirstSubtype && subtype <= LastSubtype));
        }
    }

    /// <summary>
    /// What the catalog says about a reachable lane that has no route row.
    /// Zero is not a disposition.
    /// </summary>
    public enum HostCommandLaneDisposition : byte
    {
        None = 0,

        /// <summary>
        /// Not a host-command lane. The member cannot change shared state
        /// through it, because the receiver takes the frame only from the
        /// bound host or the frame is a read-only mirror. The reason says why.
        /// </summary>
        NotHostCommandLane = 1,

        /// <summary>
        /// May change shared state, or its receive gate was not read in the
        /// slice that recorded it. It has no row until a decision is made.
        /// </summary>
        PendingDecision = 2
    }

    /// <summary>
    /// One reachable opcode, or a range of subtypes on a catalogued opcode,
    /// that has no route row, with its disposition and the reason.
    /// </summary>
    public sealed class HostCommandLaneRecord
    {
        internal HostCommandLaneRecord(
            Op legacyOp,
            bool hasSubtype,
            byte firstSubtype,
            byte lastSubtype,
            HostCommandLaneDisposition disposition,
            string reason)
        {
            LegacyOp = legacyOp;
            HasSubtype = hasSubtype;
            FirstSubtype = firstSubtype;
            LastSubtype = lastSubtype;
            Disposition = disposition;
            Reason = reason ?? string.Empty;
        }

        public Op LegacyOp { get; }

        /// <summary>False when the whole opcode is the lane.</summary>
        public bool HasSubtype { get; }

        public byte FirstSubtype { get; }

        public byte LastSubtype { get; }

        public HostCommandLaneDisposition Disposition { get; }

        /// <summary>The reviewed reason, stated in one sentence.</summary>
        public string Reason { get; }

        /// <summary>True when this record covers a frame of the opcode and subtype.</summary>
        public bool Covers(Op op, byte subtype)
        {
            return op == LegacyOp &&
                (!HasSubtype || (subtype >= FirstSubtype && subtype <= LastSubtype));
        }
    }

    /// <summary>
    /// The closed list of legacy lanes through which a member mutates shared
    /// state, by family. "Route every shared-state mutation through a host
    /// command" cannot be tracked while nobody can say which mutations there
    /// are, so the list is code: a lane is promoted by editing its row, and
    /// the suite that pins the rows makes that edit a reviewed one.
    ///
    /// This is a declaration. Nothing consults it before a mutation, and a
    /// lane missing from it runs exactly as before. The dispatcher refuses a
    /// handler token that has no row, the composition registers a handler
    /// only for a token that has one (HostCommandComposition.cs), and the
    /// host reports whether the table and its two ledgers validate once, in
    /// its start-up line. Every row says how the lane decides today, and the
    /// validated rows are the handlers that the composition registers. The
    /// lanes without a row are the unrouted records below, and the lane ledger
    /// (HostCommandLaneLedger.cs) names the owner and effect of each Pending
    /// record and the reason each chest, pickup, trade, build and craft row
    /// stays on its own code (decision B6). The catalog records what the code
    /// does today so that the distance to the validated path is a number
    /// instead of an impression.
    /// </summary>
    public static class HostCommandRouteCatalog
    {
        /// <summary>
        /// Upper bound of the table. The list is written by hand and read by
        /// people; a table past this size is a mistake, not growth.
        /// </summary>
        public const int MaximumRoutes = 64;

        public const int MaximumSourceSiteLength = 160;

        private static readonly HostCommandFamily[] FamilyTable =
        {
            HostCommandFamily.Dialogue,
            HostCommandFamily.Quest,
            HostCommandFamily.Chest,
            HostCommandFamily.Pickup,
            HostCommandFamily.Build,
            HostCommandFamily.Craft,
            HostCommandFamily.Trade,
            HostCommandFamily.Workstation,
            HostCommandFamily.Interaction,
            HostCommandFamily.Technology,
            HostCommandFamily.Death
        };

        private static readonly HostCommandRoute[] Table =
        {
            // The sender binds itself as the actor of the conversation and
            // every observer overwrites its single initiator. Two players who
            // start a conversation in the same moment both proceed.
            Whole("dialogue.start:v1", HostCommandFamily.Dialogue, Op.DialogueStart,
                HostCommandAuthorityModel.PeerBroadcast, HostCommandResourceMode.None,
                HostCommandAdoption.LegacyUnvalidated,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Progression/DialogueSync.cs#HandleRemoteDialogueStart"),

            // A member sets its task at once and asks the host to decide it against the
            // ledger. The host checks the NPC, the rank and the revision, applies a commit
            // once, and announces it on subtype 1, which is host-canonical now.
            Lane("quest.task-state:v1", HostCommandFamily.Quest, Op.QuestSync, 1, 1,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Progression/QuestSync.cs#HandleTaskState"),
            // The host decides a quest start or end against its ledger and the
            // game's own conditions (the lifecycle handler). The sender's game
            // runs neither until the host commits it. The host applies the commit
            // through the legacy receive handler, and announces it on subtypes 4
            // and 5, which are host-canonical now.
            Lane("quest.start:v1", HostCommandFamily.Quest, Op.QuestSync, 4, 4,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Progression/QuestSync.cs#HandleQuestStart"),
            Lane("quest.end:v1", HostCommandFamily.Quest, Op.QuestSync, 5, 5,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Progression/QuestSync.cs#HandleQuestEnd"),

            // The host admits a move only against the container revision and
            // token the sender saw, and remembers operation identifiers in a
            // table of its own. The subtypes are those of the version 3
            // operation frames on this opcode.
            Lane("inventory.chest-move:v1", HostCommandFamily.Chest, Op.InventorySync, 1, 2,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/InventorySync.OperationV3Handlers.cs#HandleChestMoveRequest"),

            // Claims are queued and decided once per host tick, and the
            // contenders of one drop are ranked by the shared tie-break. The
            // lane keeps its own request, result and claim table.
            Lane("drop.collect:v1", HostCommandFamily.Pickup, Op.CombatSync, 11, 13,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.SharedArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/CombatSync.DropClaims.cs#HandleDropClaimRequest"),

            // A member declines the grant it holds for a drop it will not collect (sub-type 16). The host
            // releases only the sender's own grant, for the attempt and the canonical ids the sender names,
            // and records the release before it retires the grant. No other member is named by the frame, so
            // no contender is served. The claim table is private to this lane.
            Lane("drop.claim-decline:v1", HostCommandFamily.Pickup, Op.CombatSync, 16, 16,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/CombatSync.DropClaims.cs#HandleDropClaimDecline"),

            // A member asks to buy one technology. The host checks the
            // technology, its parents and the price, and commits the unlock;
            // the buyer debits its own points after the accepting answer. The
            // host does not check the buyer's balance (owner decision 64). The
            // row claims the whole opcode the text lane travels on, so the
            // pending record for that opcode is withdrawn (see the note at
            // UnroutedTable). Script unlocks still travel on the text lane.
            Whole("technology.purchase:v1", HostCommandFamily.Technology, Op.TechSync,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Progression/TechSync.cs#HandleTechUnlockEvent"),


            // The member places the building only after the host approved its intent (decision 75, build.intent:v1
            // below), and the placement it then sends names that intent. The host creates the building only from
            // the reservation it holds for that builder, operation and spot, gives it a canonical identity, and
            // answers a placement with no matching reservation as refused after recording the refusal. The lane's
            // own reservation table decides in arrival order.
            Lane("build.place:v1", HostCommandFamily.Build, Op.SpawnSync, 5, 6,
                HostCommandAuthorityModel.HostCanonicalize, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/World/SpawnSync.cs#HandleBuildingPlacementRequest"),

            // The first valid requester holds the station under a revision
            // counted per station by this lane. The route is the grant path
            // (decision 58): its handler decides through CraftSync's live lane,
            // which writes the grant under its own gates and allocator. The
            // legacy lease request and decision frames are retired from play.
            Lane("craft.station:lease:v1", HostCommandFamily.Workstation, Op.CraftSync, 4, 5,
                HostCommandAuthorityModel.HostLease, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/CraftSync.cs#HandleLeaseRequest"),

            // A completion is accepted only from the station's holder under
            // the lease revision it names. The interact coverage inventory
            // names the same handler with a token of its own; this one is
            // deliberately different, because that inventory's tokens must
            // appear in no other product file until a handler consults it.
            Lane("craft.complete:v1", HostCommandFamily.Craft, Op.CraftSync, 1, 1,
                HostCommandAuthorityModel.HostCanonicalize, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/CraftSync.cs#HandleCraftFinished"),

            // Consent needs a newer per-side sequence and the exact pair of
            // offer revisions, and the commit is issued for that pair.
            Lane("trade.readiness:v1", HostCommandFamily.Trade, Op.PlayerTrade, 6, 6,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/PlayerTradeManager.cs#HostHandleReady"),
            Lane("trade.commit:v1", HostCommandFamily.Trade, Op.PlayerTrade, 8, 9,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/PlayerTradeManager.cs#HostHandleCommitAck"),

            // Claims on an ordinary object's death (a tree or a stone) are
            // queued with the host's own hits and decided once per host tick;
            // the contenders of one object state are ranked by the shared
            // tie-break, and the lane keeps its own request, decision, grants
            // and settled states (protocol revision 62).
            Lane("object.death:v1", HostCommandFamily.Interaction, Op.CombatSync, 14, 15,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.SharedArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs#HandleObjectDeathRequest"),

            // One operation owns an object's terminal in a ledger private to
            // this lane. As with craft completion, the interact coverage
            // inventory has its own token for one producer of this frame and
            // this row does not repeat it.
            Whole("interaction.zero-hp:v1", HostCommandFamily.Interaction, Op.InteractionZeroHp,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/World/HostAuthorityInteractionSync.cs#OnInteractionZeroHpReceived"),

            // The request names an audited occurrence and the revision the
            // member saw. It has no family of its own: it is a host-decided
            // terminal of a native flow, as the zero-HP terminal is.
            Lane("campaign.body-capacity:v1", HostCommandFamily.Interaction, Op.CampaignBodyCapacityIntent, 1, 2,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs#HandleCampaignBodyCapacityIntent"),

            // A member that closes a shared technology popup asks the host to
            // confirm it (protocol revision 66). The host decides against the
            // popup it has open, commits a confirmation once and announces it
            // on the text lane (presentation-advance, host only). The
            // confirmation has no legacy frame, so the row claims the
            // host-command request opcode it travels on. A first confirmation
            // holds the popup, so a later one is refused.
            Tokened("technology.popup:confirm:v1", HostCommandFamily.Technology,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Progression/TechSync.cs#HandlePopupConfirmationCommit"),

            // A member asks the host to open, renew or close the trade window of one NPC vendor (decision 77).
            // The host lends the vendor to one player at a time; the member's window opens only on the grant.
            // The row claims the request opcode by its token, next to the confirmation above.
            Tokened("vendor.trade:lease:v1", HostCommandFamily.Trade,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/VendorTradeLeaseSend.cs#HandleLeaseAnswer"),

            // A guest's phrase node that no scene token covers asks the host to apply its phrase unlock or blacklist change once
            // (note FK). The host decides against its own save and sends nothing more when the state is already held; members get
            // the result by the technology snapshot. The row claims the request opcode by its token.
            Tokened("phrase.write:v1", HostCommandFamily.Technology,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/PhraseWriteSend.cs#HandleAnswer"),

            // A guest's talk to a tavern visitor locks an idle point on the guest's copy, and the host locks the same point once
            // (note FG part 3). The host refuses a point another visitor holds and sends nothing more when the visitor already holds
            // it. Members get the result by the tavern snapshot. The row claims the request opcode by its token.
            Tokened("tavern.idle-lock:v1", HostCommandFamily.Interaction,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/TavernIdleLockSend.cs#HandleAnswer"),

            // A member asks the host to settle one tavern cashbox or one tavern event report, to keep or give back the
            // window's lease (notes FG, decisions 77, 96 and 102). The host runs the campaign part once and grants the
            // amount; the member's game credits its own purse. The row claims the request opcode by its token.
            Tokened("tavern.settlement:v1", HostCommandFamily.Trade,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/TavernSettlementSend.cs#HandleSettlementAnswer"),

            // The zombie worker requests (notes FI, FL, FM, FQ, FU, GD; decision 111). A member's completed zombie craft asks the
            // host to create the crafted worker once: the host checks the sender's craft lease or its completion token, runs the
            // creation's script once on its own copy in the on-behalf scope, and answers once. The same token carries the link,
            // take, porter take, craft removal (operation 5, with its ground drop) and flow removal (operation 6, no ground drop,
            // target zero when no bench links the worker). A resend is answered from the record. The row claims the request
            // opcode by its token.
            Tokened("worker.zombie:v1", HostCommandFamily.Craft,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/ZombieWorkerSend.cs#HandleCreateAnswer"),

            // A member's start of a reviewed object graph asks the host to run that graph once on its own copy (note GB;
            // decisions 106, 111, 113): a zero-health start of grave_exhume or on_craft_finished_steep_yellow_bl_R, or the
            // default interaction event of a soul extractor. The host checks the object and, for a zero-health start, the
            // death's granted winner, and answers once. A resend is answered from the record. The row claims the request
            // opcode by its token.
            Tokened("graph.onbehalf:v1", HostCommandFamily.Interaction,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/GraphOnBehalfSend.cs#HandleAnswer"),

            // A victim tells the host its ordinary death before it applies the native penalty (owner decision 82,
            // D10 default a). The host records the death once by victim, death number and nonce, and relays one
            // notice to the other players on the first record. It decides against no shared resource, so the
            // row names no contention mode beyond the revision the sender saw. The row claims the request opcode
            // by its token.
            Tokened("death.penalty-receipt:v1", HostCommandFamily.Death,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/PlayerDeathReceiptNative.cs#HandleReceiptAnswer"),

            // A member's press on the ordinary sermon asks the host whether it may start (decision 78). The
            // host decides only who may preach: one winner per church, and one sermon per bishop week from the
            // host's own prayed_this_week, which the host writes on a win. The winner's game then runs the
            // native press and its own success roll. The row claims the request opcode by its token.
            Tokened("sermon.start:v1", HostCommandFamily.Craft,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/SermonStartSend.cs#HandleStartAnswer"),

            // A guest asks the host before it runs a name-started, lobby-host story scene (decisions 89-92). The host
            // checks the sender, the spot, the scene's trigger kind and coverage, then answers once. An accepted answer
            // also fans out one approval notice to every member on opcode 131. Nothing is saved: no head moves. The
            // row claims the request opcode by its token.
            Tokened("scene.start:v1", HostCommandFamily.Interaction,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/SceneStartSend.cs#HandleStartAnswer"),

            // A guest's write inside a guest-run lobby-host scene (decisions 90 and CS). The host checks the runner's live
            // token, the graph's reach, the node, the target, and one write per token, node and firing, then applies the
            // write through its kind's applier. The hold key is the token's own key (SceneWriteLedger.TryKeyOf), so one
            // runner's writes do not wait on another runner's. The row claims the request opcode by its token.
            Tokened("scene.write:v1", HostCommandFamily.Interaction,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/SceneWriteSend.cs#HandleWriteAnswer"),

            // A member hands a BlackList, ForceExecute or ForceExecuteCond call to
            // the host instead of running it. The host applies an accepted call
            // once. Its blacklist reaches members in technology slot 10, and its
            // forced run publishes the changed campaign parameters. The row claims
            // the whole opcode the member republish travelled on (Op.PlayerParity,
            // which the member republish used before this route). Other member
            // player-state snapshots still travel on that opcode and keep their
            // own pending record in UnroutedTable's note; this row does not review
            // them. The kind is one byte of the payload (decision 62, option a).
            Whole("gamelogics.request:v1", HostCommandFamily.Technology, Op.PlayerParity,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.ValidatedHostCommand,
                HostCommandIntentPolicy.Required, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Progression/GameLogicsRequestRoute.cs#HandleRequest"),
            // A member reports that a world object it holds was destroyed. The host takes the
            // report only from the admitted member the frame names as its actor, only for the
            // incarnation it holds, and never for an older one, then relays it. A member applies
            // a destroy only when it comes from its session's host, and only for an admitted actor.
            Whole("world.destroy:v1", HostCommandFamily.Interaction, Op.WGODestroy,
                HostCommandAuthorityModel.HostCanonicalize, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/World/WGODestructionSync.cs#OnWGODestroyReceived"),


            // A member reports a reviewed quest item as acquired or used, and the host judges it
            // against its own record. The transport admits the frame only when the lane policy
            // accepts its role, session, sender and own report, and a refused report changes no
            // record. The row claims the whole opcode. The receiver is in the Steam transport file,
            // which the catalog names only for this row and the body-capacity row.
            Whole("story.item-record:v1", HostCommandFamily.Quest, Op.StoryItemRecord,
                HostCommandAuthorityModel.HostCanonicalize, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Network/Steam/SteamP2PManager.StoryQuestItems.cs#HandleStoryQuestItem"),

            // The host decides a member's item grant. It refuses unless its EnableCheats is on, the
            // sender is a current validated member and the target is current. The grant takes no
            // resource, so the lane arbitrates nothing and its adoption is a host decision without a
            // resource.
            Whole("debug.give:v1", HostCommandFamily.Pickup, Op.DebugGiveRequest,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.None,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Chat/DebugCommands/GiveCommand.cs#HandleGiveRequestMessage"),

            // The host decides a member's kill. It keeps an intent table per epoch, requester and
            // intent ID, and refuses unless its EnableCheats is on, the sender is an admitted member
            // of the session epoch and the target is current. No resource is arbitrated.
            Whole("debug.kill:v1", HostCommandFamily.Death, Op.DebugKillRequest,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.None,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Chat/DebugCommands/KillCommand.cs#HandleKillRequestMessage"),

            // A member reports the stage of its granted kill to the host. The host records it only
            // from the target it approved for that intent and for the session epoch, and records it
            // once. No resource is arbitrated.
            Whole("debug.kill-outcome:v1", HostCommandFamily.Death, Op.DebugKillOutcome,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.None,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Chat/DebugCommands/KillCommand.cs#HandleKillOutcomeMessage"),

            // The four dialogue frames a member sends about its own conversation. Each is bound to
            // the sender's own actor and its own retained dialogue record. Observers apply what the
            // sender reports, as dialogue.start does.
            Whole("dialogue.advance:v1", HostCommandFamily.Dialogue, Op.DialogueAdvance,
                HostCommandAuthorityModel.PeerBroadcast, HostCommandResourceMode.None,
                HostCommandAdoption.LegacyUnvalidated,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Progression/DialogueSync.cs#HandleRemoteDialogueAdvance"),
            Whole("dialogue.end:v1", HostCommandFamily.Dialogue, Op.DialogueEnd,
                HostCommandAuthorityModel.PeerBroadcast, HostCommandResourceMode.None,
                HostCommandAdoption.LegacyUnvalidated,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Progression/DialogueSync.cs#HandleRemoteDialogueEnd"),
            // The answer is taken only from the menu's own owner, for the grant the owner's
            // options frame installed for it, once and in the grant's own generation.
            Whole("dialogue.choice:v1", HostCommandFamily.Dialogue, Op.DialogueChoice,
                HostCommandAuthorityModel.PeerBroadcast, HostCommandResourceMode.None,
                HostCommandAdoption.LegacyUnvalidated,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Progression/DialogueSync.cs#HandleRemoteDialogueChoice"),
            // The options are installed only for the sender's own actor, in a generation above the
            // last one that owner used.
            Whole("dialogue.options:v1", HostCommandFamily.Dialogue, Op.DialogueOptions,
                HostCommandAuthorityModel.PeerBroadcast, HostCommandResourceMode.None,
                HostCommandAdoption.LegacyUnvalidated,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Progression/DialogueSync.cs#HandleRemoteDialogueOptions"),


            // A member's completion of an NPC interaction. Peers retire only the sender's own
            // retained observation, and only for the same tag and object.
            Whole("npc.interaction-complete:v1", HostCommandFamily.Interaction, Op.NpcInteractionComplete,
                HostCommandAuthorityModel.PeerBroadcast, HostCommandResourceMode.None,
                HostCommandAdoption.LegacyUnvalidated,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Patches/Online/World/NpcInteractionSyncPatches.cs#OnRemoteNpcInteractionComplete"),

            // A member's intro-skip commit. The host accepts it once, only from a lobby participant,
            // and only while its arbiter holds a grant. The grant is one owner's hold, so the lane
            // is exclusive.
            Whole("intro.skip:v1", HostCommandFamily.Interaction, Op.SkipIntro,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Patches/Online/Progression/SkipIntroCutscene.cs#OnRemoteSkipIntro"),

            // The host arbitrates the intro-skip hold: a request and a cancel from the owner only,
            // and a progress report from the holder. Members take a grant or release only from the
            // lobby owner.
            Whole("intro.skip-state:v1", HostCommandFamily.Interaction, Op.IntroSkipState,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Patches/Online/Progression/SkipIntroCutscene.cs#OnIntroSkipStateReceived"),
            // A member's sleep state and wake completion reach the host, which decides the sleep roster,
            // quorum and wake. The host admits a member frame only from a current remote player with exactly
            // its bytes, and records only the sender's own flags, and a frame at or below the sender's floor
            // changes nothing. The host-to-member snapshot and wake-all frames on this opcode are admitted
            // only from the expected host, and are not this row's member lane.
            Whole("sleep.roster:v1", HostCommandFamily.Interaction, Op.SleepSync,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Environment/GameTimeSync.cs#HandleSleepSyncMessage"),
            // A member reports a fish it discovered (FishingSync sub-type 3). Only the host takes the report, and only
            // from an admitted remote player that is not the bound host. The host checks the fish against its catalog
            // and the sender's sequence, then adds the fish and its species once. A repeated report changes nothing.
            // No resource is arbitrated.
            Lane("fishing.discovery-report:v1", HostCommandFamily.Interaction, Op.FishingSync, 3, 3,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.None,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/FishingSync.cs#HandleFishDiscoveryReport"),
            // A member claims the working station of one craft (CraftSync sub-type 2) and releases it (sub-type 3). The
            // host takes either only from a remote player under the session's authorization. It refuses a claim while
            // this host or another player holds the station, or while a pregranted lease is required and missing. A
            // release is taken only from the player the host recorded as the holder. Contenders are served in arrival
            // order.
            Lane("craft.authority:v1", HostCommandFamily.Workstation, Op.CraftSync, 2, 3,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/CraftSync.cs#HandleAuthorityClaim"),

            // A member asks the host before the builder pays (decision 75). The host runs ordered checks (admitted
            // actor, placeable recipe, the zone it computes for the spot, a free footprint, room), reserves the
            // footprint for a bounded time, records the reservation, and approves on sub-type 18 or refuses on the
            // placement lane. A builder who cannot pay declines on sub-type 19 and the host releases the spot.
            // Contenders for a footprint are served in arrival order by a table private to the lane.
            Lane("build.intent:v1", HostCommandFamily.Build, Op.SpawnSync, 17, 19,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/World/SpawnSync.BuildingIntents.cs#HandleBuildingIntentRequest"),

            // The canceller of a craft that another player paid for asks the host (sub-type 6). The host judges the
            // job, the operation and the payer it recorded at the start, holds the station for the canceller and
            // orders the payer (7); the payer credits its own materials and answers (8); the host answers the
            // canceller with a verdict (9). Sub-types 10 and 11 tell a member to restore or retire its own payer
            // record. The settlement table and its replay memory are private to the lane, and a refusal changes
            // nothing.
            Lane("craft.settlement:v1", HostCommandFamily.Craft, Op.CraftSync, 6, 11,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/CraftSync.Settlement.cs#HandleSettleRequest"),

            // The crafter reports the container consume of a start or the container produce of a completion, and the
            // host applies it to its own copy of the containers and answers applied or refused (sub-types 12 and
            // 13). The host checks the sender, repeats an applied key from its once-only record, checks the request
            // against its job and lease revision, and applies every entry or none.
            Lane("craft.container-delta:v1", HostCommandFamily.Craft, Op.CraftSync, 12, 13,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/Gameplay/CraftSync.ContainerDelta.cs#HandleContainerDelta"),

            // The machine that runs a scene's walk of a story NPC announces the start (21) and the stop (22) to the
            // host, which relays them (23, 24). The member has already started the walk; the host admits the start
            // only from the sender it names, for an NPC it resolves, and either a GD point it resolves (a walk to a GD
            // tag gets no reach check) or a position end within the reach cap of the NPC's position on the host (the
            // cap is not the sender's reach), while no other runner holds that NPC and the scene is newer than the
            // runner's last, and logs a refusal with no answer. A table private to the lane records the walks.
            Lane("npc.story-walk:v1", HostCommandFamily.Interaction, Op.SpawnSync, 21, 24,
                HostCommandAuthorityModel.HostCanonicalize, HostCommandResourceMode.ExclusiveHold,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/World/SpawnSync.StoryWalks.cs#HandleStoryWalkStart"),

            // A member's remove click on a shared building or object that the game removes at once is a request to
            // the host (decision 95), with the object's unique id and the incarnation the member holds. The host
            // checks the sender, the target, the dismantle rule and the payer of a station's craft, applies the
            // native removal once, and answers nothing to a repeated operation and refunds nothing again.
            Lane("world.removal:v1", HostCommandFamily.Interaction, Op.SpawnSync, 25, 25,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/World/SpawnSync.Removal.cs#HandleRemovalRequest"),

            // The same request for a timed removal (decisions 107 and 109): sub-type 26 starts one and sub-type 27
            // cancels one, and anyone may cancel. The host decides against the same removal ledger and the same
            // incarnation, runs the native start or cancel once, and answers a refusal on sub-type 28.
            Lane("world.removal-timed:v1", HostCommandFamily.Interaction, Op.SpawnSync, 26, 27,
                HostCommandAuthorityModel.HostRequestResult, HostCommandResourceMode.OptimisticRevision,
                HostCommandAdoption.FeatureLocalArbitration,
                HostCommandIntentPolicy.Forbidden, HostCommandCustodyClass.SessionOnly,
                "Multiplayer/World/SpawnSync.TimedRemoval.cs#HandleTimedRemovalRequest"),
        };

        /// <summary>Every route, in table order.</summary>
        public static readonly IReadOnlyList<HostCommandRoute> Routes = Array.AsReadOnly(Table);

        /// <summary>Every family a route may belong to, in enum order.</summary>
        public static readonly IReadOnlyList<HostCommandFamily> Families = Array.AsReadOnly(FamilyTable);

        private const HostCommandLaneDisposition NotLane = HostCommandLaneDisposition.NotHostCommandLane;
        private const HostCommandLaneDisposition Pending = HostCommandLaneDisposition.PendingDecision;

        // Reachable lanes with no row: the opcodes a member may send to the
        // host that have no catalogued subtype, then the uncatalogued subtypes
        // of catalogued opcodes. Only the lanes whose receiver takes the frame from the
        // bound host alone, the lanes whose receiver writes no state (CosmeticsRequest,
        // the GD zone observation, the hit reaction), DungeonEntry (its own slice), and the
        // unused or obsolete InteractionRequest and PlayerParamSync are recorded as not
        // host-command lanes.
        // Every other entry is listed for a decision, and no row was added for it.
        private static readonly HostCommandLaneRecord[] UnroutedTable =
        {
            Unrouted(Op.TimeSync, NotLane,
                "Host clock sample. A receiver adopts it only from the lobby owner, so a member's copy changes no shared time."),
            Unrouted(Op.DungeonSync, NotLane,
                "Host dungeon snapshot. Subscribers accept it only from the current host."),
            Unrouted(Op.DungeonEntry, NotLane,
                "Guest dungeon entry request and answer. The host decides it from its canonical registry and occupancy; members apply only the host's answer."),
            Unrouted(Op.WGOTransformSync, NotLane,
                "Host-canonical world object transform. A client takes it only from its session's host (the Steam transport's live transform scope), and the host drops it (LiveWGOTransformSync.cs, OnTransformSyncReceived)."),

            Unrouted(Op.InteractionRequest, NotLane,
                "Obsolete. Nothing sends it: SendInteractionRequestToHost has no caller, and the host refuses every frame it receives and writes nothing (HostAuthorityInteractionSync.cs, OnInteractionRequestReceived). The opcode is kept."),
            Unrouted(Op.PlayerParamSync, NotLane,
                "Unused. No member sends it (SendPlayerParamSyncToHost and BroadcastPlayerParamSync have no caller), and no subscriber takes the frame (OnPlayerParamSyncReceived has none). A future receiver must apply a member's parameters to that member's own character only."),

            // Op.PlayerParity has no record here: the gamelogics.request:v1 row claims
            // the whole opcode. Other member player-state snapshots still travel on
            // it and are not reviewed by any row; that residual is in
            // GAME_LOGICS_RUNTIME.md.
            // ZoneNavSync is split by sub-type: the wire admits only sub-types 0 to 6 (ZoneNavMessageCodec.EnsureWireFieldCoverage).
            UnroutedSubtypes(Op.ZoneNavSync, 0, 0, NotLane,
                "Full zone and navigation snapshot. A client takes it only from its session host (the Steam transport's ZoneNav snapshot receive, IsZoneNavMessageCurrent), and the host refuses it (ZoneNavSync.Snapshots.cs, ApplyFullSnapshotPayload)."),
            UnroutedSubtypes(Op.ZoneNavSync, 1, 1, Pending,
                "Zone discovered. Any admitted roster peer may add a zone id to the campaign's known zones on the host and on each client, with the sender, sequence and envelope checks as the only gates (ZoneNavSync.Events.cs, HandleZoneEvent and ApplyZoneDiscovery). Open finding in TODO.md."),
            UnroutedSubtypes(Op.ZoneNavSync, 2, 2, NotLane,
                "GD point state. A receiver takes it only from the session host (ZoneNavSync.Events.cs, PointEventSenderAdmitted)."),
            UnroutedSubtypes(Op.ZoneNavSync, 3, 3, Pending,
                "Zone enabled. Any admitted roster peer may enable or disable a world zone by id on the host and on each client, with no owner check (ZoneNavSync.Events.cs, HandleZoneEvent and ApplyZoneEnabledEvent). Members send it for their own zone changes (ZoneNavSync.LocalWorldZones.cs). Open finding in TODO.md."),
            UnroutedSubtypes(Op.ZoneNavSync, 4, 4, Pending,
                "Teleport lock. A receiver writes the lock onto its own character only when the sender is in that character's scene (ZoneNavSync.Events.cs, ApplyTeleportEvent; decision 86). The row shape for that scene check is not decided."),
            UnroutedSubtypes(Op.ZoneNavSync, 5, 5, NotLane,
                "GD zone transition. The receiver logs it and writes no state (ZoneNavSync.Events.cs, ObserveGDZoneEvent)."),
            UnroutedSubtypes(Op.ZoneNavSync, 6, 6, Pending,
                "GD point request. The host alone applies it, and only from an admitted member within reach of the point (ZoneNavSync.Events.cs, PointEventSenderAdmitted and GDPointRequestAdmitted). The row mode for a host decision on a GD point is not classified."),
            // Op.TechSync has no record here: the technology.purchase row claims
            // the whole opcode, and a catalog cannot list one opcode twice. The
            // opcode still carries the text lane for script unlocks and tech
            // presentation, which no row reviews. That residual is in
            // TECHNOLOGY_LEGACY_EVENT_LANE.md.
            Unrouted(Op.StateBaseline, Pending,
                "Host snapshots and member reports. A client takes the host-authored kinds only from its session host (the Steam transport's baseline receive, IsCurrentBaselineSender). A host takes a member's report frames only against that member's own pending request, and the receipt writes only that member's record (OnlineCoopManager.StateBaselines.cs, OnStateBaselineReceived; OnlineCoopManager.ConvergenceAck.cs, HandleConvergenceReport). No row shape is decided for the report kinds."),
            Unrouted(Op.PlayerIdentificationColor, Pending,
                "Colour claim and host-authored assignment. A member's claim is admitted only from an admitted peer and changes only that peer's own entry, and the host refuses a hue another character holds (PlayerIdentificationColorSync.cs, HandleClaim; PlayerIdentificationCampaign.cs, TryReplaceColor). The row form has no revision or hold for a contended hue."),
            Unrouted(Op.CosmeticsRequest, NotLane,
                "Member cosmetics request. The answering peer only sends its own cosmetics back to the sender (CosmeticsSync.cs, OnCosmeticsRequested, SendCosmeticsTo) and writes no state, so a member cannot change shared state through it."),

            Unrouted(Op.CutsceneComplete, Pending,
                "Member cutscene completion. The receiver ends only the retained session that the sender started, matched by sender, script, origin, zone and the run number the frame carries (CutsceneSyncPatches.RemoteSessions.cs, TryCaptureRemoteCutsceneCompletion). It applies the completion to its own character, and applies the Gerry campaign effect only after host evidence (CutsceneSyncPatches.cs, OnCutsceneCompleteReceived and TryAuthorizeGerryCampaignSideEffects). No row shape is decided for these effects."),
            Unrouted(Op.CutsceneSync, Pending,
                "Member cutscene start, replayed on peers. The frame carries the sender's run number and a flags byte (bit 0 = late join, which is observed and never replayed from its first line). The receiver keeps a retained session for the sender's own actor, one per sender, and another run of the same script replaces it (CutsceneSyncPatches.cs, OnCutsceneSyncReceived). The Gerry campaign effect needs host evidence on the host, or a frame from the current lobby owner on a client (CutsceneSyncPatches.cs, TryAuthorizeGerryCampaignSideEffects). No row shape is decided."),
            Unrouted(Op.NpcInteraction, Pending,
                "Member NPC interaction, replayed on peers. A frame is admitted only when its claimed owner is the sender, or the sender is the current host (NpcInteractionAdmissionPolicy.cs, Admits, called from NpcInteractionSyncPatches.cs, OnRemoteNpcInteraction). The host decides a Donkey request there, and no row shape is decided for that decision."),

            // Op.HostCommandRequest has no record here: the technology.popup:confirm:v1
            // row claims the opcode, and a catalog cannot list one opcode twice.
            // Other host-command tokens are refused by the registry, not by a row.

            UnroutedSubtypes(Op.FishingSync, 0, 2, NotLane,
                "Host-canonical fish knowledge (sub-types 0 and 1) is taken only from the session's bound host, and the last-bait sub-type (2) is refused for every sender (FishingSyncAdmission.Judge)."),
            UnroutedSubtypes(Op.QuestSync, 0, 0, NotLane,
                "Full quest snapshot. The transport admits it only to a client from its session host (the Steam transport snapshot receive, QuestSnapshots.cs, IsQuestMessageCurrent), so a member cannot author it."),
            UnroutedSubtypes(Op.QuestSync, 2, 3, Pending,
                "Met-NPC and remove-NPC events. Any admitted roster peer may add or remove an NPC id on the campaign's known-NPC list, on the host and on each client, with the sender, sequence and session checks as the only gates (QuestSync.Events.cs, dispatch; QuestSync.cs, HandleMetNpc and HandleRemoveNpc). Open finding in TODO.md."),
            UnroutedSubtypes(Op.CraftSync, 0, 0, Pending,
                "Craft snapshot. A member accepts it only from the host. On the host an entry is applied only for a station whose craft authority the sender holds (CraftSync.Preparation.cs, TryPrepareCraftBatch, policy.Owner == sender), and no row shape is decided for that owner check."),
            UnroutedSubtypes(Op.SpawnSync, 0, 1, NotLane,
                "WGO spawned and replaced notices. A client takes them only from the lobby owner, and the host returns before them (SpawnSync.cs, OnSpawnSyncReceivedCore, IsExpectedHost), so a member cannot send them."),
            UnroutedSubtypes(Op.SpawnSync, 2, 2, Pending,
                "Flow placement request. The host applies a member's placement of a story object with no ownership check when the member holds no NPC visual authority (SpawnSync.cs, HandleFlowPlacementRequest, ApplyFlowPlacement); the sender is observed and the write applied, not enforced (SpawnSync.MemberEdits.cs, ObserveUnauthorizedFlowPlacement). Open finding in TODO.md."),
            UnroutedSubtypes(Op.SpawnSync, 3, 3, NotLane,
                "Canonical flow placement. A client takes it only from the lobby owner, and the host returns before it (SpawnSync.cs, OnSpawnSyncReceivedCore, IsExpectedHost)."),
            UnroutedSubtypes(Op.SpawnSync, 4, 4, Pending,
                "WGO replace request. The host replaces the object a member names by unique id with the object the member serializes, behind the lobby session guard and the install check of the serialized object, and neither checks ownership (SpawnSync.cs, HandleWgoReplaceRequest, ApplyWgoReplacement, AdmitWgoInstall); the replacement is observed, not enforced. Open finding in TODO.md."),
            UnroutedSubtypes(Op.SpawnSync, 7, 10, NotLane,
                "Building preview request and end, and their canonical forms. A preview is a per-sender cursor the host keeps out of the world registry and saves (SpawnSync.cs, ApplyBuildingPreview, ApplyBuildingPreviewEnd, and the unregister in CreateRemoteBuildingPreview); the canonical forms are taken only from the lobby owner on a client."),
            UnroutedSubtypes(Op.SpawnSync, 11, 11, Pending,
                "Cutscene actor spawn request. The host takes it only from a member that holds NPC visual authority (SpawnSync.cs, HandleCutsceneActorSpawnRequest, IsRemoteNpcVisualAuthority), and that member may overwrite an object the host holds; the overwrite is observed, not enforced (ObserveNpcOverwrite). Residual, not decided."),
            UnroutedSubtypes(Op.SpawnSync, 12, 14, NotLane,
                "Canonical cutscene actor spawn, puff request and canonical puff. The canonical forms are taken only from the lobby owner on a client, and the puff request writes no world state: the host draws the effect once and relays it through its own de-duplication table (SpawnSync.cs, HandlePuffFxRequest, TryMarkPuffFxRelay)."),
            UnroutedSubtypes(Op.SpawnSync, 15, 15, Pending,
                "Interaction events request. The host rewrites the queued interaction events of an object a member names, found by unique id, tag or nearest object id, with no ownership check; the rewrite is observed, not enforced (SpawnSync.cs, HandleInteractionEventsRequest, ApplyInteractionEvents). Open finding in TODO.md."),
            UnroutedSubtypes(Op.SpawnSync, 16, 16, NotLane,
                "Canonical interaction events. A client takes them only from the lobby owner, and the host returns before them (SpawnSync.cs, OnSpawnSyncReceivedCore, IsExpectedHost)."),
            UnroutedSubtypes(Op.SpawnSync, 20, 20, NotLane,
                "NPC schedule walk. A client takes it only from the lobby owner, and the host returns before it (SpawnSync.cs, OnSpawnSyncReceivedCore, IsExpectedHost)."),
            UnroutedSubtypes(Op.SpawnSync, 28, 28, NotLane,
                "Removal refusal. A client takes it only from the lobby owner, and the host returns before it (SpawnSync.cs, OnSpawnSyncReceivedCore, IsExpectedHost)."),
            UnroutedSubtypes(Op.CombatSync, 0, 0, Pending,
                "WGO hit point change. Any admitted peer may set the hit points of an ordinary object. A member's value is capped at the object's maximum, and an absolute value is refused only for shared mobs and shared work objects (CombatSync.cs, HandleWgoHpChange; CombatReceivePolicy.cs, RouteOf). Open finding in TODO.md."),
            UnroutedSubtypes(Op.CombatSync, 1, 1, NotLane,
                "Object death event. Nothing sends it, and CombatReceivePolicy refuses it before any handler (CombatReceivePolicy.cs, RouteOf default; CombatSync.cs, CombatReceivePolicy.Admits)."),
            UnroutedSubtypes(Op.CombatSync, 2, 2, Pending,
                "Drop create. Any admitted peer may create a drop, but only under a net id that names the sender as its producer, and the item must match the producer's own item document (CombatSync.DropCreate.cs, DropCreateAdmission.Decide, DropItemClaimPolicy.TryMatch). Not decided whether this is a broadcast lane or needs a host decision."),
            UnroutedSubtypes(Op.CombatSync, 3, 3, Pending,
                "Drop collect. On the host a member collects only with its claim on the drop, or for an exact tracked carry-class item with no claim (CombatSync.DropClaims.cs, AdmitRemoteDropCollect; CombatSync.cs, HandleDropCollect); a member takes it only from the lobby owner. The row shape for this immediate settlement is not decided."),
            UnroutedSubtypes(Op.CombatSync, 4, 5, Pending,
                "Durability and progress change. Any lobby member may set the durability or progress of any object, with no owner or producer check; progress is clamped only by the work indicator (CombatSync.cs, HandleWgoDurabilityChange, HandleWgoProgressChange). Open finding in TODO.md."),
            UnroutedSubtypes(Op.CombatSync, 6, 6, NotLane,
                "Hit reaction. The handler plays the damage presentation on the object and writes no field of it (CombatSync.cs, HandleWgoHitReaction)."),
            UnroutedSubtypes(Op.CombatSync, 7, 7, Pending,
                "Death animation. An admitted peer may claim the death of an ordinary object named by unique id and object id; the first claim per object state zeroes its hit points. The claim is checked, but there is no owner or reach check (CombatSync.cs, HandleWgoDeathAnimation; CombatSync.DeathClaims.cs, AdmitIncomingDeathClaim). Open finding in TODO.md."),
            UnroutedSubtypes(Op.CombatSync, 8, 8, Pending,
                "Drop position. Any admitted peer may move a tracked drop by its net id, with no owner check (CombatSync.cs, HandleDropPosition, ResolveDrop). Open finding in TODO.md."),
            UnroutedSubtypes(Op.CombatSync, 9, 9, NotLane,
                "Mob target. The host returns before it, and a client takes it only from the lobby owner (CombatReceivePolicy.cs, RouteOf and Admits)."),
            UnroutedSubtypes(Op.CombatSync, 10, 10, Pending,
                "Story spawner request. The host acts only for a remote player that holds NPC visual authority, for a tutorial spawner while the tutorial is active, with a per-origin sequence (CombatSync.Spawners.cs, HandleStorySpawner); it then destroys that spawner's mobs and reactivates it. Not decided as a row."),
            UnroutedSubtypes(Op.InventorySync, 3, 7, NotLane,
                "Operation version 3 personal lanes. The host keeps a member's personal use, personal checkpoint and chest result acknowledgement only in records keyed by that member (OperationV3PersonalHandlers.cs, HandlePersonalUseRequest and HandlePersonalInventoryCheckpoint; OperationV3Handlers.cs, HandleChestMoveResultAck). The host-to-member sub-types are refused by the host, which takes them only from the lobby owner on a client (OperationV3Lifetime.cs, TryCaptureInboundOperationV3Lease)."),
            UnroutedSubtypes(Op.PlayerTrade, 0, 0, Pending,
                "Trade request from a member. The host admits it only for an admitted member, a party the policy allows, a new history ID, and no busy or sleeping player (PlayerTradeManager.cs, HostHandleRequest). The row mode for the invitee's slot is not classified."),
            UnroutedSubtypes(Op.PlayerTrade, 1, 1, NotLane,
                "Trade invitation. The wire direction admits it only from the host (PlayerTradeWireCodec.IsValidDirection), so a member cannot send it."),
            UnroutedSubtypes(Op.PlayerTrade, 2, 3, Pending,
                "Trade acceptance and decline. The host takes them only from the invitee of the trade (PlayerTradeManager.cs, HostHandleAccept and HostHandleDecline, PlayerTradePartyPolicy.MayAnswer). The row mode for the invitee's slot is not classified."),
            UnroutedSubtypes(Op.PlayerTrade, 4, 4, NotLane,
                "Trade begin. The wire direction admits it only from the host (PlayerTradeWireCodec.IsValidDirection), so a member cannot send it."),
            UnroutedSubtypes(Op.PlayerTrade, 5, 5, Pending,
                "Trade offer. The host takes it only from a party member of a begun trade, at a newer offer revision, and it writes that member's own offer side and clears both sides' readiness (PlayerTradeManager.cs, HostHandleOffer, TryGetBegunHostTrade and TryUpdateOffer). No row mode is classified for it."),
            UnroutedSubtypes(Op.PlayerTrade, 7, 7, Pending,
                "Trade cancel. The host takes it only from a party member of the trade. A committed trade replays its frozen decision, and an uncommitted cancellation records the terminal decision and returns the escrow (PlayerTradeManager.cs, HostHandleCancel and CancelHostTrade)."),
            UnroutedSubtypes(Op.PlayerTrade, 10, 10, Pending,
                "Trade cancel settled. The host clears only the sender's own in-transit cancellation window, for the same session and binding (PlayerTradeManager.cs, HostHandleCancelSettled; PlayerTradeManager.Hold.cs, ClearTerminalCancelInTransit). The row mode is not classified."),
        };

        /// <summary>
        /// Every reachable opcode and uncatalogued subtype without a row, in
        /// the order of the table. A new reachable frame must be added here or
        /// to the table of rows, or the coverage pin fails.
        /// </summary>
        public static readonly IReadOnlyList<HostCommandLaneRecord> UnroutedLanes =
            Array.AsReadOnly(UnroutedTable);

        /// <summary>
        /// The record that covers a frame, or null when none does. A frame
        /// with a row is not looked up here.
        /// </summary>
        public static HostCommandLaneRecord FindUnrouted(Op op, byte subtype)
        {
            for (int i = 0; i < UnroutedTable.Length; i++)
            {
                if (UnroutedTable[i].Covers(op, subtype))
                    return UnroutedTable[i];
            }

            return null;
        }

        /// <summary>
        /// The disposition counts of <see cref="UnroutedLanes"/>, for the
        /// startup line. The counts are of records, not of frames.
        /// </summary>
        public static string DescribeUnrouted()
        {
            int notLane = 0;
            int pending = 0;
            for (int i = 0; i < UnroutedTable.Length; i++)
            {
                if (UnroutedTable[i].Disposition == HostCommandLaneDisposition.NotHostCommandLane)
                    notLane++;
                else if (UnroutedTable[i].Disposition == HostCommandLaneDisposition.PendingDecision)
                    pending++;
            }

            return "unrouted_records=" + UnroutedTable.Length +
                " not_host_command=" + notLane +
                " pending=" + pending;
        }

        /// <summary>
        /// The route registered under a token, or null. The comparison is
        /// ordinal and exact: a token is an identity, not a search term.
        /// </summary>
        public static HostCommandRoute Find(string handlerToken)
        {
            if (string.IsNullOrEmpty(handlerToken))
                return null;

            for (int i = 0; i < Table.Length; i++)
            {
                if (string.Equals(Table[i].HandlerToken, handlerToken, StringComparison.Ordinal))
                    return Table[i];
            }

            return null;
        }

        /// <summary>
        /// The routes of one family, in table order. The array is the
        /// caller's own; an unknown family has none.
        /// </summary>
        public static HostCommandRoute[] ForFamily(HostCommandFamily family)
        {
            var routes = new List<HostCommandRoute>();
            for (int i = 0; i < Table.Length; i++)
            {
                if (Table[i].Family == family)
                    routes.Add(Table[i]);
            }

            return routes.ToArray();
        }

        /// <summary>
        /// The families that have no route, in enum order. Empty is the only
        /// healthy value: a family without a row is a kind of mutation nobody
        /// has looked at, not a kind that is safe.
        /// </summary>
        public static string[] FindUncovered()
        {
            return FindUncovered(Table);
        }

        internal static string[] FindUncovered(HostCommandRoute[] routes)
        {
            var uncovered = new List<string>();
            for (int f = 0; f < FamilyTable.Length; f++)
            {
                bool covered = false;
                for (int i = 0; routes != null && i < routes.Length && !covered; i++)
                    covered = routes[i] != null && routes[i].Family == FamilyTable[f];
                if (!covered)
                    uncovered.Add(FamilyTable[f].ToString());
            }

            return uncovered.ToArray();
        }

        /// <summary>
        /// One line with the size of every adoption status, so a log or a
        /// review shows how many lanes still run outside the validated path.
        /// </summary>
        public static string DescribeCoverage()
        {
            return DescribeCoverage(Table);
        }

        internal static string DescribeCoverage(HostCommandRoute[] routes)
        {
            int legacy = 0;
            int featureLocal = 0;
            int shared = 0;
            int validated = 0;
            int count = 0;
            for (int i = 0; routes != null && i < routes.Length; i++)
            {
                if (routes[i] == null)
                    continue;

                count++;
                switch (routes[i].Adoption)
                {
                    case HostCommandAdoption.LegacyUnvalidated:
                        legacy++;
                        break;
                    case HostCommandAdoption.FeatureLocalArbitration:
                        featureLocal++;
                        break;
                    case HostCommandAdoption.SharedArbitration:
                        shared++;
                        break;
                    case HostCommandAdoption.ValidatedHostCommand:
                        validated++;
                        break;
                }
            }

            return "routes=" + count +
                " legacy=" + legacy +
                " feature_local=" + featureLocal +
                " shared=" + shared +
                " validated=" + validated;
        }

        /// <summary>
        /// True when the shipped table is a usable inventory and both lane
        /// ledgers match it exactly: every Pending record has one owner entry,
        /// and every chest, pickup, trade, build and craft row that still runs on
        /// its own code has its retained reason (HostCommandLaneLedger.cs). The
        /// first violation is reported by its code and the position only.
        /// </summary>
        public static bool Validate(out string firstViolation)
        {
            return Validate(Table, out firstViolation) &&
                HostCommandLaneLedger.Validate(Table, UnroutedTable, out firstViolation);
        }

        internal static bool Validate(HostCommandRoute[] routes, out string firstViolation)
        {
            HostCommandRouteFault fault;
            int row;
            if (ValidateTable(routes, out fault, out row))
            {
                firstViolation = string.Empty;
                return true;
            }

            firstViolation = GetDiagnosticCode(fault) + " row=" + row;
            return false;
        }

        /// <summary>
        /// Checks a table against the rules a row cannot break without
        /// misdescribing a lane: a canonical and unique token, a real family,
        /// model, mode and status, an ordered discriminator range, no two
        /// rows claiming one frame, a status that agrees with the model and
        /// the mode, a stated intent policy and custody class, and a source
        /// site in the expected shape. Whether the row is true of the code is
        /// the suite's job; this cannot read source.
        /// </summary>
        internal static bool ValidateTable(
            HostCommandRoute[] routes,
            out HostCommandRouteFault fault,
            out int faultRow)
        {
            faultRow = -1;
            if (routes == null || routes.Length == 0)
            {
                fault = HostCommandRouteFault.TableEmpty;
                return false;
            }

            if (routes.Length > MaximumRoutes)
            {
                fault = HostCommandRouteFault.CapacityExceeded;
                return false;
            }

            for (int i = 0; i < routes.Length; i++)
            {
                faultRow = i;
                HostCommandRoute route = routes[i];
                if (route == null)
                {
                    fault = HostCommandRouteFault.RowMissing;
                    return false;
                }

                fault = ValidateRow(route);
                if (fault != HostCommandRouteFault.None)
                    return false;

                for (int earlier = 0; earlier < i; earlier++)
                {
                    HostCommandRoute other = routes[earlier];
                    if (string.Equals(other.HandlerToken, route.HandlerToken, StringComparison.Ordinal))
                    {
                        fault = HostCommandRouteFault.HandlerTokenDuplicate;
                        return false;
                    }

                    if (other.LegacyOp == route.LegacyOp &&
                        !(other.TokenDiscriminated && route.TokenDiscriminated) &&
                        (!other.HasSubtype || !route.HasSubtype ||
                         (route.FirstSubtype <= other.LastSubtype && other.FirstSubtype <= route.LastSubtype)))
                    {
                        fault = HostCommandRouteFault.LaneOverlap;
                        return false;
                    }
                }
            }

            faultRow = -1;
            fault = HostCommandRouteFault.None;
            return true;
        }

        /// <summary>
        /// Stable code for a fault. It never contains text from a row.
        /// </summary>
        public static string GetDiagnosticCode(HostCommandRouteFault fault)
        {
            switch (fault)
            {
                case HostCommandRouteFault.None:
                    return "host_command_route.ok";
                case HostCommandRouteFault.TableEmpty:
                    return "host_command_route.table_empty";
                case HostCommandRouteFault.CapacityExceeded:
                    return "host_command_route.capacity_exceeded";
                case HostCommandRouteFault.RowMissing:
                    return "host_command_route.row_missing";
                case HostCommandRouteFault.HandlerTokenInvalid:
                    return "host_command_route.handler_token_invalid";
                case HostCommandRouteFault.HandlerTokenDuplicate:
                    return "host_command_route.handler_token_duplicate";
                case HostCommandRouteFault.FamilyInvalid:
                    return "host_command_route.family_invalid";
                case HostCommandRouteFault.LegacyOpInvalid:
                    return "host_command_route.legacy_op_invalid";
                case HostCommandRouteFault.SubtypeRangeInvalid:
                    return "host_command_route.subtype_range_invalid";
                case HostCommandRouteFault.LaneOverlap:
                    return "host_command_route.lane_overlap";
                case HostCommandRouteFault.ModelInvalid:
                    return "host_command_route.model_invalid";
                case HostCommandRouteFault.ResourceModeInvalid:
                    return "host_command_route.resource_mode_invalid";
                case HostCommandRouteFault.AdoptionInvalid:
                    return "host_command_route.adoption_invalid";
                case HostCommandRouteFault.AdoptionInconsistent:
                    return "host_command_route.adoption_inconsistent";
                case HostCommandRouteFault.SourceSiteInvalid:
                    return "host_command_route.source_site_invalid";
                case HostCommandRouteFault.IntentPolicyInvalid:
                    return "host_command_route.intent_policy_invalid";
                case HostCommandRouteFault.CustodyClassInvalid:
                    return "host_command_route.custody_class_invalid";
                default:
                    return "host_command_route.unknown";
            }
        }

        private static HostCommandRouteFault ValidateRow(HostCommandRoute route)
        {
            if (!ActorOperationContract.IsCanonicalHandlerToken(route.HandlerToken))
                return HostCommandRouteFault.HandlerTokenInvalid;
            if (!IsFamily(route.Family))
                return HostCommandRouteFault.FamilyInvalid;
            if ((byte)route.LegacyOp == 0)
                return HostCommandRouteFault.LegacyOpInvalid;
            if (route.TokenDiscriminated && (route.LegacyOp != Op.HostCommandRequest || route.HasSubtype))
                return HostCommandRouteFault.LegacyOpInvalid;
            if (route.HasSubtype
                    ? route.FirstSubtype > route.LastSubtype
                    : route.FirstSubtype != 0 || route.LastSubtype != 0)
            {
                return HostCommandRouteFault.SubtypeRangeInvalid;
            }

            if (route.Model != HostCommandAuthorityModel.PeerBroadcast &&
                route.Model != HostCommandAuthorityModel.HostRequestResult &&
                route.Model != HostCommandAuthorityModel.HostLease &&
                route.Model != HostCommandAuthorityModel.HostCanonicalize)
            {
                return HostCommandRouteFault.ModelInvalid;
            }

            if (route.ResourceMode != HostCommandResourceMode.None &&
                route.ResourceMode != HostCommandResourceMode.OptimisticRevision &&
                route.ResourceMode != HostCommandResourceMode.ExclusiveHold)
            {
                return HostCommandRouteFault.ResourceModeInvalid;
            }

            if (route.Adoption != HostCommandAdoption.LegacyUnvalidated &&
                route.Adoption != HostCommandAdoption.FeatureLocalArbitration &&
                route.Adoption != HostCommandAdoption.SharedArbitration &&
                route.Adoption != HostCommandAdoption.ValidatedHostCommand)
            {
                return HostCommandRouteFault.AdoptionInvalid;
            }

            // A lane that arbitrates has a way of excluding, and a lane that
            // does not has none; a broadcast has no decision to arbitrate
            // with; and a lease is a hold by definition.
            bool arbitrates = route.Adoption != HostCommandAdoption.LegacyUnvalidated;
            // A host decision that holds no contended resource is the one arbitrating status with no mode:
            // the debug grant and kill requests hold nothing a second peer could contend for, and the host
            // alone decides each one it answers. Every other arbitrating row still states a mode.
            bool hostDecisionWithoutResource = route.Adoption == HostCommandAdoption.FeatureLocalArbitration &&
                route.ResourceMode == HostCommandResourceMode.None &&
                route.Model == HostCommandAuthorityModel.HostRequestResult;
            if ((arbitrates != (route.ResourceMode != HostCommandResourceMode.None) && !hostDecisionWithoutResource) ||
                (route.Model == HostCommandAuthorityModel.PeerBroadcast && arbitrates) ||
                (route.Model == HostCommandAuthorityModel.HostLease &&
                 route.ResourceMode != HostCommandResourceMode.ExclusiveHold))
            {
                return HostCommandRouteFault.AdoptionInconsistent;
            }

            // A row with no stated policy or class would let a route default
            // silently; zero and every undefined value are refused.
            if (route.IntentPolicy != HostCommandIntentPolicy.Required &&
                route.IntentPolicy != HostCommandIntentPolicy.Forbidden)
            {
                return HostCommandRouteFault.IntentPolicyInvalid;
            }

            if (route.CustodyClass != HostCommandCustodyClass.SessionOnly &&
                route.CustodyClass != HostCommandCustodyClass.Durable)
            {
                return HostCommandRouteFault.CustodyClassInvalid;
            }

            return IsSourceSite(route.SourceSite)
                ? HostCommandRouteFault.None
                : HostCommandRouteFault.SourceSiteInvalid;
        }

        private static bool IsFamily(HostCommandFamily family)
        {
            for (int i = 0; i < FamilyTable.Length; i++)
            {
                if (FamilyTable[i] == family)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// A relative C# file with forward slashes, one separator and a
        /// method name. Nothing here may climb out of the source root or
        /// carry a character a path or an identifier does not need.
        /// </summary>
        internal static bool IsSourceSite(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaximumSourceSiteLength)
                return false;

            int separator = value.IndexOf(HostCommandRoute.SourceSiteSeparator);
            const string extension = ".cs";
            if (separator <= extension.Length || separator == value.Length - 1 ||
                string.CompareOrdinal(value, separator - extension.Length, extension, 0, extension.Length) != 0 ||
                value[0] == '/' || value.IndexOf("..", StringComparison.Ordinal) >= 0 ||
                value.IndexOf("//", StringComparison.Ordinal) >= 0)
            {
                return false;
            }

            for (int i = 0; i < separator; i++)
            {
                char c = value[i];
                if (!IsLetterOrDigit(c) && c != '/' && c != '.' && c != '_')
                    return false;
            }

            if (value[separator + 1] >= '0' && value[separator + 1] <= '9')
                return false;
            for (int i = separator + 1; i < value.Length; i++)
            {
                if (!IsLetterOrDigit(value[i]) && value[i] != '_')
                    return false;
            }

            return true;
        }

        private static bool IsLetterOrDigit(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
        }

        private static HostCommandLaneRecord Unrouted(
            Op legacyOp,
            HostCommandLaneDisposition disposition,
            string reason)
        {
            return new HostCommandLaneRecord(legacyOp, false, 0, 0, disposition, reason);
        }

        private static HostCommandLaneRecord UnroutedSubtypes(
            Op legacyOp,
            byte firstSubtype,
            byte lastSubtype,
            HostCommandLaneDisposition disposition,
            string reason)
        {
            return new HostCommandLaneRecord(legacyOp, true, firstSubtype, lastSubtype, disposition, reason);
        }

        private static HostCommandRoute Whole(
            string handlerToken,
            HostCommandFamily family,
            Op legacyOp,
            HostCommandAuthorityModel model,
            HostCommandResourceMode resourceMode,
            HostCommandAdoption adoption,
            HostCommandIntentPolicy intentPolicy,
            HostCommandCustodyClass custodyClass,
            string sourceSite)
        {
            return new HostCommandRoute(handlerToken, family, legacyOp, false, 0, 0,
                model, resourceMode, adoption, intentPolicy, custodyClass, sourceSite);
        }

        private static HostCommandRoute Tokened(
            string handlerToken,
            HostCommandFamily family,
            HostCommandAuthorityModel model,
            HostCommandResourceMode resourceMode,
            HostCommandAdoption adoption,
            HostCommandIntentPolicy intentPolicy,
            HostCommandCustodyClass custodyClass,
            string sourceSite)
        {
            return new HostCommandRoute(handlerToken, family, Op.HostCommandRequest, false, 0, 0,
                model, resourceMode, adoption, intentPolicy, custodyClass, sourceSite, true);
        }

        private static HostCommandRoute Lane(
            string handlerToken,
            HostCommandFamily family,
            Op legacyOp,
            byte firstSubtype,
            byte lastSubtype,
            HostCommandAuthorityModel model,
            HostCommandResourceMode resourceMode,
            HostCommandAdoption adoption,
            HostCommandIntentPolicy intentPolicy,
            HostCommandCustodyClass custodyClass,
            string sourceSite)
        {
            return new HostCommandRoute(handlerToken, family, legacyOp, true, firstSubtype, lastSubtype,
                model, resourceMode, adoption, intentPolicy, custodyClass, sourceSite);
        }
    }

    /// <summary>
    /// One route row that a script effect family's outcome travels under: the
    /// row's handler token, and whether that row's handler validates this
    /// family's effect. A row that only claims the lane the effect rides on
    /// does not validate it.
    /// </summary>
    public sealed class FamilyRouteToken
    {
        internal FamilyRouteToken(string handlerToken, bool validates)
        {
            HandlerToken = handlerToken ?? string.Empty;
            Validates = validates;
        }

        /// <summary>The handler token of one existing route row.</summary>
        public string HandlerToken { get; }

        /// <summary>
        /// True when the row's handler validates this family's effect. False
        /// when the row only claims the lane the effect reaches the other
        /// machines on, and the effect is not reviewed by the row.
        /// </summary>
        public bool Validates { get; }
    }

    /// <summary>
    /// One script effect family, named by its flow node in the script effect
    /// catalog, and the route rows its outcomes travel under.
    /// </summary>
    public sealed class HostCommandFamilyRoute
    {
        internal HostCommandFamilyRoute(string nodeName, FamilyRouteToken[] tokens, string reason)
        {
            NodeName = nodeName ?? string.Empty;
            Tokens = Array.AsReadOnly(tokens ?? Array.Empty<FamilyRouteToken>());
            Reason = reason ?? string.Empty;
        }

        /// <summary>The flow node name, as the script effect catalog spells it.</summary>
        public string NodeName { get; }

        /// <summary>The rows this family's outcomes travel under, each with its validation value.</summary>
        public IReadOnlyList<FamilyRouteToken> Tokens { get; }

        /// <summary>The reviewed reason, stated in one sentence.</summary>
        public string Reason { get; }
    }

    /// <summary>
    /// The join table from script effect families to route tokens. It declares
    /// which rows a family's effect travels under, and whether each row's
    /// handler validates it. Nothing reads it at runtime: no handler,
    /// registration or play path consults it.
    ///
    /// Per the owner's decision 72 (Q13 option a) each family gets one host
    /// command token. The tokens listed here are the rows that exist today. A
    /// token for a family whose script entries are not yet host-decided is a
    /// future route, added with that work, so no row is listed for it here.
    ///
    /// A family appears here only when a route row already claims the lane its
    /// effect reaches the other machines on. A family whose lane has no row is
    /// absent, and the document says why for each one.
    /// </summary>
    public static class HostCommandFamilyRoutes
    {
        /// <summary>Upper bound of the table, in families.</summary>
        public const int MaximumEntries = 16;

        private static readonly HostCommandFamilyRoute[] Table =
        {
            // The member sets the task at once and asks the host to decide it. The lane is
            // QuestSync subtype 1, which the task-state row claims and validates.
            new HostCommandFamilyRoute("Flow_SetTaskState", new[]
                {
                    new FamilyRouteToken("quest.task-state:v1", true),
                },
                "Native task state, announced by the host on QuestSync subtype 1."),

            // The craft unlock, the phrase unlock and the blacklist change ride the TechSync
            // opcode, which the purchase row claims whole. The row validates purchases only, so
            // none of these three is validated by it.
            new HostCommandFamilyRoute("Flow_UnlockCraft", new[]
                {
                    new FamilyRouteToken("technology.purchase:v1", false),
                },
                "Native craft unlock, broadcast as a text prefix on TechSync (whole-opcode claim, not validated)."),
            // Note FK: a guest's run with no scene token asks the host through phrase.write:v1, which validates its request. The
            // host's result, and the host's own runs, reach the members on the technology snapshot (the whole-opcode claim).
            new HostCommandFamilyRoute("Flow_UnlockPhrase", new[]
                {
                    new FamilyRouteToken("technology.purchase:v1", false),
                    new FamilyRouteToken("phrase.write:v1", true),
                },
                "Native phrase unlock: the guest's request rides phrase.write:v1; the host's state reaches members on the technology snapshot on TechSync (whole-opcode claim, not validated)."),
            new HostCommandFamilyRoute("Flow_AddPhraseToBlacklist", new[]
                {
                    new FamilyRouteToken("technology.purchase:v1", false),
                    new FamilyRouteToken("phrase.write:v1", true),
                },
                "Native blacklist add and removal: the guest's request rides phrase.write:v1; the host's state reaches members on the technology snapshot on TechSync (whole-opcode claim, not validated)."),
            new HostCommandFamilyRoute("Flow_BlackListPhrase", new[]
                {
                    new FamilyRouteToken("technology.purchase:v1", false),
                    new FamilyRouteToken("phrase.write:v1", true),
                },
                "Native blacklist add: the guest's request rides phrase.write:v1; the host's state reaches members on the technology snapshot on TechSync (whole-opcode claim, not validated)."),

            // The check reaches the other machines only through a quest it starts or ends. Those
            // outcomes travel on the start and end rows, which validate them.
            new HostCommandFamilyRoute("Flow_CheckKeyQuest", new[]
                {
                    new FamilyRouteToken("quest.start:v1", true),
                    new FamilyRouteToken("quest.end:v1", true),
                },
                "Key quest check, whose outcomes are a quest start or end on QuestSync subtypes 4 and 5."),

            // Flow_AddRelation is not in this table. Its "_rel_" keys are the campaign
            // relationship family the ownership policy already classes, and it rides
            // PlayerParamSync, whose catalog row is still a pending unrouted record. Its
            // mapping comes with that row.
        };

        /// <summary>Every family in the table, in table order.</summary>
        public static readonly IReadOnlyList<HostCommandFamilyRoute> Entries = Array.AsReadOnly(Table);

        /// <summary>
        /// The rows a family's outcomes travel under, or an empty list when the
        /// family is not in the table. Each family has one entry.
        /// </summary>
        public static IReadOnlyList<FamilyRouteToken> TokensFor(string nodeName)
        {
            if (!string.IsNullOrEmpty(nodeName))
            {
                for (int i = 0; i < Table.Length; i++)
                {
                    if (string.Equals(Table[i].NodeName, nodeName, StringComparison.Ordinal))
                        return Table[i].Tokens;
                }
            }

            return Array.Empty<FamilyRouteToken>();
        }

        /// <summary>
        /// The counts of the table, for the test that pins them: families, the
        /// family-to-row pairs, the distinct tokens, and the pairs whose row
        /// validates the effect and whose row does not.
        /// </summary>
        public static string Describe()
        {
            int pairs = 0, validating = 0, tokens = 0;
            for (int i = 0; i < Table.Length; i++)
            {
                for (int j = 0; j < Table[i].Tokens.Count; j++)
                {
                    pairs++;
                    if (Table[i].Tokens[j].Validates)
                        validating++;
                    if (FirstPairOf(Table[i].Tokens[j].HandlerToken) == pairs - 1)
                        tokens++;
                }
            }

            return "families=" + Table.Length + " pairs=" + pairs + " tokens=" + tokens +
                " validating=" + validating + " not_validating=" + (pairs - validating);
        }

        /// <summary>The position, in table order, of the first pair that names a token.</summary>
        private static int FirstPairOf(string token)
        {
            int position = 0;
            for (int i = 0; i < Table.Length; i++)
            {
                for (int j = 0; j < Table[i].Tokens.Count; j++)
                {
                    if (string.Equals(Table[i].Tokens[j].HandlerToken, token, StringComparison.Ordinal))
                        return position;
                    position++;
                }
            }

            return -1;
        }
    }
}
