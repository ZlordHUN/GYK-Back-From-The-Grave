using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Who may author the state a payload applies.
    ///
    /// This is the second half of the opcode admission rule. The direction table
    /// answers "may this role send this opcode at all"; this table answers "which
    /// owner does the state it carries belong to, and whose value may be applied".
    /// One opcode often carries both a request and a canonical answer (a client
    /// asks on `QuestSync`, the host answers on `QuestSync`), so the direction is
    /// deliberately bidirectional while the applied state is host-canonical. A
    /// subsystem that applies that state must therefore prove the sender, and this
    /// table is the single reviewed statement of what it has to prove.
    /// </summary>
    public enum OpAuthority
    {
        /// <summary>
        /// No declared authority. Never dispatched: an opcode that gained a
        /// direction but no ownership declaration is refused rather than handled
        /// with an implicit rule.
        /// </summary>
        None = 0,

        /// <summary>
        /// Admission, lobby control, keepalive and bulk framing. The payload
        /// carries no gameplay state, so a lobby member's identity is the only
        /// requirement and the direction table already applies it.
        /// </summary>
        EnvelopeOnly = 1,

        /// <summary>
        /// The sender authors its own actor, presentation or session state. A
        /// receiver may mirror it for that exact actor and must never adopt it as
        /// campaign or character state.
        /// </summary>
        LocalOwnerOnly = 2,

        /// <summary>
        /// Only the exact current lobby owner's value may be applied. A member
        /// that sends this opcode may request; it may not supply the applied value.
        /// </summary>
        HostCanonical = 3,

        /// <summary>
        /// Any admitted member may author this request. The owning subsystem
        /// decides whether to honour it, and the decision is not a value merge.
        /// </summary>
        MemberRequest = 4,

        /// <summary>
        /// A member authors an event it has already applied on its own side, and
        /// each observer applies that event under the sender's own sequence. No
        /// host decides it, and it never installs canonical state. Used only by a
        /// subtype declaration (see <see cref="OpcodeOwnershipPolicy"/>); an
        /// opcode is not declared with it.
        /// </summary>
        PeerBroadcast = 5
    }

    /// <summary>
    /// The ownership class and required authority of every dispatched application
    /// opcode, in the vocabulary of the ownership policy. It is checked before any
    /// handler parses a payload, so a payload that gained no owner is refused
    /// instead of being handled with an unwritten rule.
    /// </summary>
    public static class OpcodeOwnershipPolicy
    {
        /// <summary>
        /// The ownership and authority of one subtype of an opcode. An opcode
        /// with no subtype table answers exactly as <see cref="TryGetOwnership(Op, out StateOwnershipKind, out OpAuthority)"/>
        /// for every subtype. A subtype the table does not name keeps the opcode
        /// declaration. The table holds only what a reviewed decision declared.
        /// </summary>
        public static bool TryGetOwnership(Op op, byte subtype, out StateOwnershipKind ownership,
            out OpAuthority authority)
        {
            if (!TryGetOwnership(op, out ownership, out authority))
                return false;
            if (TryGetSubtypeAuthority(op, subtype, out OpAuthority subtypeAuthority))
                authority = subtypeAuthority;
            return true;
        }

        /// <summary>
        /// The per-subtype authority table. Only QuestSync has one: the full
        /// snapshot (0), the task state (1) and the quest start and end
        /// announcements (4 and 5) are host-canonical, and the met-NPC and
        /// remove-NPC events (2 and 3) are peer broadcasts. Members ask for a task,
        /// a start or an end on the host command route, so a member's frame of
        /// subtype 1, 4 or 5 is refused. Any other subtype keeps the opcode
        /// declaration.
        /// </summary>
        private static bool TryGetSubtypeAuthority(Op op, byte subtype, out OpAuthority authority)
        {
            authority = OpAuthority.None;
            if (op != Op.QuestSync)
                return false;
            switch (subtype)
            {
                case 0:
                case 1:
                case 4:
                case 5:
                    authority = OpAuthority.HostCanonical;
                    return true;
                case 2:
                case 3:
                    authority = OpAuthority.PeerBroadcast;
                    return true;
                default:
                    return false;
            }
        }

        public static bool TryGetOwnership(Op op, out StateOwnershipKind ownership,
            out OpAuthority authority)
        {
            switch (op)
            {
                // ---- Admission, lobby control and framing -------------------
                case Op.Hello:
                case Op.Ping:
                case Op.Pong:
                case Op.Invite:
                case Op.LobbyRequest:
                case Op.LobbyInfo:
                case Op.GameStart:
                case Op.RunningGameJoinRequest:
                case Op.RunningGameJoinResponse:
                case Op.RunningGameJoinCancel:
                case Op.GameLoaded:
                case Op.ReadyToPlay:
                case Op.WorldEntryBarrier:
                case Op.WorldGenerationEnvelope:
                case Op.Heartbeat:
                case Op.PeerHealthProbe:
                case Op.LobbyKick:
                case Op.HostSaveListRequest:
                case Op.HostSaveList:
                case Op.HostSaveSelected:
                case Op.ManualSaveActivity:
                case Op.JoinerProfileCommit:
                case Op.ChatMessage:
                    ownership = StateOwnershipKind.SessionRuntime;
                    authority = OpAuthority.EnvelopeOnly;
                    return true;
                // Log text only: the host writes it into its log file and applies nothing.
                case Op.ClientLogRelay:
                    ownership = StateOwnershipKind.SessionRuntime;
                    authority = OpAuthority.EnvelopeOnly;
                    return true;

                case Op.WorldParticipantRoster:
                    ownership = StateOwnershipKind.SessionRuntime;
                    authority = OpAuthority.HostCanonical;
                    return true;

                case Op.SaveRequest:
                case Op.SaveStart:
                case Op.SaveChunk:
                case Op.SaveEnd:
                case Op.SaveAck:
                case Op.CheckpointTransfer:
                case Op.NativeBootstrapEnrollment:
                    ownership = StateOwnershipKind.SessionRuntime;
                    authority = OpAuthority.EnvelopeOnly;
                    return true;

                // The member asks for a host-command decision on campaign state,
                // and the host answers with its result. The host decides and the
                // receiver applies nothing until the handler exists (S2).
                case Op.HostCommandRequest:
                    ownership = StateOwnershipKind.Campaign;
                    authority = OpAuthority.MemberRequest;
                    return true;
                case Op.HostCommandResult:
                    ownership = StateOwnershipKind.Campaign;
                    authority = OpAuthority.HostCanonical;
                    return true;

                // The multiplayer save lane moves round bookkeeping and the
                // sender's own character body to the host, which frames and
                // admits that body under its typed checkpoint route; the funnel
                // applies none of it. Each inner kind's finer ownership row is in
                // MultiplayerSaveLanePolicy.
                case Op.MultiplayerSave:
                    ownership = StateOwnershipKind.SessionRuntime;
                    authority = OpAuthority.EnvelopeOnly;
                    return true;

                // ---- Sender-authored actor and presentation -----------------
                // A receiver mirrors these for the sender's own actor only.
                case Op.PlayerPosition:
                case Op.PlayerState:
                case Op.PlayerAnimation:
                case Op.PlayerVisualSync:
                case Op.WorkIndicatorSync:
                case Op.FishingPresentation:
                case Op.NpcVisualSync:
                case Op.DialogueBubble:
                case Op.DialogueHover:
                case Op.CutsceneWalkTo:
                case Op.CutsceneCamera:
                case Op.SceneTeleport:
                case Op.SceneFacing:
                case Op.PresentationCommand:
                case Op.GuestPresentation:
                    ownership = StateOwnershipKind.SessionRuntime;
                    authority = OpAuthority.LocalOwnerOnly;
                    return true;

                // ---- Sender-authored decisions and consent ------------------
                // The sender authors only its own choice, readiness or presence;
                // the subsystem binds it to the acting actor.
                case Op.CosmeticsRequest:
                case Op.DialogueStart:
                case Op.DialogueAdvance:
                case Op.DialogueEnd:
                case Op.DialogueChoice:
                case Op.DialogueOptions:
                case Op.CutsceneSync:
                case Op.CutsceneComplete:
                case Op.NpcInteraction:
                case Op.NpcInteractionComplete:
                case Op.SkipIntro:
                case Op.IntroSkipState:
                case Op.InteractionRequest:
                case Op.InteractionZeroHp:
                case Op.SleepSync:
                case Op.PlayerTrade:
                    ownership = StateOwnershipKind.SessionRuntime;
                    authority = OpAuthority.MemberRequest;
                    return true;

                // ---- The sender's own character -----------------------------
                // Cosmetics and identification colour are character-owned; the
                // colour assignment is host-authored, so it is host-canonical.
                case Op.PlayerCosmetics:
                    ownership = StateOwnershipKind.Character;
                    authority = OpAuthority.LocalOwnerOnly;
                    return true;
                case Op.PlayerIdentificationColor:
                    ownership = StateOwnershipKind.Character;
                    authority = OpAuthority.HostCanonical;
                    return true;

                // ---- Mixed player state -------------------------------------
                // These carry campaign, character and session values side by
                // side, so each value is classified by the ownership policy
                // rather than by the opcode as a whole.
                case Op.PlayerParity:
                case Op.PlayerParamSync:
                case Op.InventorySync:
                    ownership = StateOwnershipKind.ContextualSplit;
                    authority = OpAuthority.MemberRequest;
                    return true;

                // ---- Host-canonical shared campaign and world state ----------
                case Op.TimeSync:
                case Op.WGODestroy:
                case Op.WeatherSync:
                case Op.WGOStateSync:
                case Op.WGOTransformSync:
                case Op.CraftSync:
                case Op.TechSync:
                case Op.QuestSync:
                case Op.ZoneNavSync:
                case Op.CombatSync:
                case Op.SpawnSync:
                case Op.DungeonSync:
                case Op.WorkerSync:
                case Op.FishingSync:
                case Op.DLCSync:
                case Op.StateBaseline:
                    ownership = StateOwnershipKind.Campaign;
                    authority = OpAuthority.HostCanonical;
                    return true;

                // The member supplies only an audited occurrence identity; the
                // host resolves it against current campaign state and applies the
                // canonical body-capacity projection. The result shares this op.
                case Op.CampaignBodyCapacityIntent:
                    ownership = StateOwnershipKind.Campaign;
                    authority = OpAuthority.MemberRequest;
                    return true;

                // A member supplies only the identity of a reviewed quest item and
                // whether the story acquired or used it up; the host judges that
                // against its record and answers with the whole record, which a
                // member installs only from the exact lobby owner.
                case Op.StoryItemRecord:
                    ownership = StateOwnershipKind.Campaign;
                    authority = OpAuthority.MemberRequest;
                    return true;

                // Guest dungeon entry: a guest asks for a shared floor and reports its own entry or
                // exit; the host decides and records occupancy, and its answer returns on the same opcode.
                case Op.DungeonEntry:
                    ownership = StateOwnershipKind.Campaign;
                    authority = OpAuthority.MemberRequest;
                    return true;

                // ---- Host-authored grants and commands -----------------------
                case Op.DebugGiveGrant:
                case Op.DebugGiveResult:
                case Op.DebugKillGrant:
                case Op.DebugKillResult:
                case Op.AchievementRelay:
                    ownership = StateOwnershipKind.Character;
                    authority = OpAuthority.HostCanonical;
                    return true;

                // ---- Member-authored requests for a host decision ------------
                case Op.DebugGiveRequest:
                case Op.DebugKillRequest:
                case Op.DebugKillOutcome:
                    ownership = StateOwnershipKind.Character;
                    authority = OpAuthority.MemberRequest;
                    return true;

                // ---- Retired ------------------------------------------------
                default:
                    ownership = StateOwnershipKind.Unclassified;
                    authority = OpAuthority.None;
                    return false;
            }
        }

        /// <summary>
        /// True when a payload may be dispatched at all. An opcode with no
        /// ownership declaration is refused, so adding an opcode without
        /// classifying the state it applies is a rejected packet rather than an
        /// implicit rule.
        /// </summary>
        public static bool IsClassified(Op op)
        {
            return TryGetOwnership(op, out StateOwnershipKind ownership,
                       out OpAuthority authority) &&
                   ownership != StateOwnershipKind.Unclassified &&
                   authority != OpAuthority.None;
        }

        /// <summary>
        /// True only for a declared host-canonical lane supplied by the host.
        /// This is not general dispatch permission: envelopes, requests and
        /// sender-authored/mixed lanes do not grant canonical install authority.
        /// Subtypes, fields and actor/session lifetime still need validation.
        /// </summary>
        public static bool CanApplyHostCanonical(Op op, bool senderIsHost)
        {
            if (!TryGetOwnership(op, out _,
                    out OpAuthority authority))
            {
                return false;
            }

            return authority == OpAuthority.HostCanonical && senderIsHost;
        }

        /// <summary>
        /// The subtype form of <see cref="CanApplyHostCanonical(Op, bool)"/>. A
        /// peer-broadcast subtype is never host-canonical, so this is false for it
        /// whatever the sender; the caller decides what a peer broadcast needs.
        /// </summary>
        public static bool CanApplyHostCanonical(Op op, byte subtype, bool senderIsHost)
        {
            if (!TryGetOwnership(op, subtype, out _,
                    out OpAuthority authority))
            {
                return false;
            }

            return authority == OpAuthority.HostCanonical && senderIsHost;
        }

        /// <summary>
        /// True when this payload's own character state may be adopted from the
        /// sender. Only a payload that the sender authors for its own character
        /// qualifies; a host-canonical grant is not the sender's own state.
        /// </summary>
        public static bool CanAdoptSenderCharacterState(Op op)
        {
            if (!TryGetOwnership(op, out StateOwnershipKind ownership,
                    out OpAuthority authority))
            {
                return false;
            }

            return ownership == StateOwnershipKind.Character &&
                   authority == OpAuthority.LocalOwnerOnly;
        }

        /// <summary>
        /// True when the declared ownership and authority can actually be
        /// exercised through the declared direction. A host-canonical payload on a
        /// lane the host may not send, or a sender-authored payload on a lane only
        /// the host may send, is a classification the wire can never satisfy: the
        /// two tables disagree about who authors the state, so the payload is
        /// refused instead of being dispatched with an authority its direction
        /// forbids. Framing and admission carry no authored gameplay value, so any
        /// dispatched direction can exercise an envelope declaration.
        /// </summary>
        public static bool IsReachable(Op op)
        {
            if (!TryGetOwnership(op, out StateOwnershipKind ownership,
                    out OpAuthority authority))
            {
                return false;
            }

            if (!OpcodeDirectionPolicy.TryGetDirection(op, out OpDirection direction))
                return false;

            return IsAuthorityReachable(ownership, authority, direction);
        }

        /// <summary>
        /// The subtype form of <see cref="IsReachable(Op)"/>, judged with the
        /// subtype's own authority. The direction is the opcode's, because the
        /// direction table has no subtype rows.
        /// </summary>
        public static bool IsReachable(Op op, byte subtype)
        {
            if (!TryGetOwnership(op, subtype, out StateOwnershipKind ownership,
                    out OpAuthority authority))
            {
                return false;
            }

            if (!OpcodeDirectionPolicy.TryGetDirection(op, out OpDirection direction))
                return false;

            return IsAuthorityReachable(ownership, authority, direction);
        }

        /// <summary>
        /// The pure reachability rule behind <see cref="IsReachable"/>: which
        /// directions can exercise which declared authority. Extracted so the rule
        /// itself is testable without fabricating an opcode table entry. An
        /// envelope declaration carries no authored value, so any dispatched
        /// direction exercises it; everything else requires the role that authors
        /// the applied value to be able to send the opcode.
        /// </summary>
        public static bool IsAuthorityReachable(StateOwnershipKind ownership,
            OpAuthority authority, OpDirection direction)
        {
            if ((ownership != StateOwnershipKind.Campaign &&
                 ownership != StateOwnershipKind.Character &&
                 ownership != StateOwnershipKind.SessionRuntime &&
                 ownership != StateOwnershipKind.ContextualSplit) ||
                authority == OpAuthority.None ||
                (direction != OpDirection.HostToClient &&
                 direction != OpDirection.ClientToHost &&
                 direction != OpDirection.Bidirectional &&
                 direction != OpDirection.BulkTransfer))
            {
                return false;
            }

            switch (authority)
            {
                case OpAuthority.EnvelopeOnly:
                    return ownership == StateOwnershipKind.SessionRuntime;
                case OpAuthority.HostCanonical:
                    // The host authors the applied value, so the host must be able
                    // to send the opcode.
                    return direction == OpDirection.HostToClient ||
                           direction == OpDirection.Bidirectional;
                case OpAuthority.LocalOwnerOnly:
                case OpAuthority.MemberRequest:
                case OpAuthority.PeerBroadcast:
                    // A member authors its own actor, its own request or its own
                    // broadcast event, so a member must be able to send the opcode.
                    return direction == OpDirection.ClientToHost ||
                           direction == OpDirection.Bidirectional;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The complete admission rule for one dispatched opcode: a declared owner,
        /// a declared authority, and a direction through which that authority can
        /// be exercised.
        /// </summary>
        public static bool IsAdmitted(Op op)
        {
            return IsClassified(op) && IsReachable(op);
        }

        /// <summary>
        /// The opcodes whose declared authority their declared direction cannot
        /// exercise, in enum order. Empty is the only healthy value: a non-empty
        /// list is a contradiction between the two policy tables, not a payload
        /// fault, and names the declaration that has to change.
        /// </summary>
        public static string[] FindUnreachable()
        {
            var unreachable = new List<string>();
            foreach (Op op in Enum.GetValues(typeof(Op)))
                if (IsClassified(op) && !IsReachable(op))
                    unreachable.Add(op.ToString());
            return unreachable.ToArray();
        }

        /// <summary>
        /// One log line naming the opcode, its declared ownership and authority,
        /// and the sender role, so a rejection is diagnosable.
        /// </summary>
        public static string DescribeViolation(Op op, StateOwnershipKind ownership,
            OpAuthority authority, bool senderIsHost)
        {
            return $"{op} carries {ownership} state requiring {authority}; " +
                   $"sender_role={(senderIsHost ? "host" : "client")}";
        }

        public static string DescribeCoverage()
        {
            var counts = new Dictionary<OpAuthority, int>();
            int classified = 0;
            foreach (Op op in Enum.GetValues(typeof(Op)))
            {
                if (!IsClassified(op)) continue;
                classified++;
                TryGetOwnership(op, out _, out OpAuthority authority);
                counts.TryGetValue(authority, out int existing);
                counts[authority] = existing + 1;
            }

            var builder = new System.Text.StringBuilder();
            builder.Append("opcodes=").Append(classified)
                .Append(" envelope=").Append(Count(counts, OpAuthority.EnvelopeOnly))
                .Append(" local_owner=").Append(Count(counts, OpAuthority.LocalOwnerOnly))
                .Append(" host_canonical=").Append(Count(counts, OpAuthority.HostCanonical))
                .Append(" member_request=").Append(Count(counts, OpAuthority.MemberRequest))
                .Append(" unreachable=").Append(FindUnreachable().Length);
            return builder.ToString();
        }

        private static int Count(Dictionary<OpAuthority, int> counts, OpAuthority authority)
        {
            int value;
            return counts.TryGetValue(authority, out value) ? value : 0;
        }
    }
}
