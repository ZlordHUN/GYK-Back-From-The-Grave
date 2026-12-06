using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Why the session head ledger refused a call. The set is closed and
    /// carries nothing a peer wrote. Zero is the nothing-was-refused value.
    /// </summary>
    public enum ActorOperationHeadLedgerFailure : byte
    {
        None = 0,
        InvalidSessionEpoch,
        InvalidRevision,
        InvalidActor,
        DuplicateActor,
        CapacityExceeded,
        NotAdmitted,
        MissingContext,
        SessionEpochMismatch,
        StaleCampaignRevision,
        StaleCharacterRevision,
        InvalidScope,
        RevisionExhausted
    }

    /// <summary>
    /// Why a heads notice did not decode. Truncation, trailing bytes and an
    /// oversized roster are separate values so a host log can tell a cut
    /// frame from a forged one.
    /// </summary>
    public enum ActorOperationHeadsNoticeFailure : byte
    {
        None = 0,
        MissingNotice,
        Truncated,
        UnsupportedVersion,
        InvalidSessionEpoch,
        InvalidCampaignRevision,
        TooManyActors,
        TrailingData,
        InvalidActor,
        InvalidCharacterRevision,
        NonCanonicalOrder
    }

    /// <summary>
    /// The decoded form of a heads notice: the session epoch, the campaign
    /// head and one character head per admitted actor, as the host stated
    /// them at one instant. It is a claim about that instant only. The
    /// receiver must already know the bytes came from the host, must compare
    /// the epoch with the session it is in, and must not let an older notice
    /// lower a head it has already seen; none of that is decided here.
    /// </summary>
    public sealed class ActorOperationHeadsNotice
    {
        private readonly ulong[] actors;
        private readonly ulong[] characterRevisions;

        internal ActorOperationHeadsNotice(
            ulong sessionEpoch,
            ulong campaignRevision,
            ulong[] actors,
            ulong[] characterRevisions)
        {
            SessionEpoch = sessionEpoch;
            CampaignRevision = campaignRevision;
            this.actors = (ulong[])actors.Clone();
            this.characterRevisions = (ulong[])characterRevisions.Clone();
        }

        public ulong SessionEpoch { get; }
        public ulong CampaignRevision { get; }
        public int ActorCount => actors.Length;

        /// <summary>Actors are listed in ascending Steam ID order.</summary>
        public ulong GetActorAt(int index)
        {
            return actors[index];
        }

        public ulong GetCharacterRevisionAt(int index)
        {
            return characterRevisions[index];
        }

        /// <summary>
        /// The two revisions one actor stamps on its next command. False,
        /// with both values zero, when the notice does not list that actor:
        /// a player the host has not admitted has nothing to stamp.
        /// </summary>
        public bool TryGetHeads(
            ulong actorSteamId,
            out ulong campaignRevision,
            out ulong characterRevision)
        {
            campaignRevision = 0UL;
            characterRevision = 0UL;
            if (actorSteamId == 0UL)
                return false;

            for (int index = 0; index < actors.Length; index++)
            {
                if (actors[index] != actorSteamId)
                    continue;

                campaignRevision = CampaignRevision;
                characterRevision = characterRevisions[index];
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// The source of the two heads every universal host command is stamped
    /// with: one campaign head for the shared world and one character head
    /// per admitted actor. It is the dispatcher's authority, and it sits
    /// behind IHostCommandAuthority on purpose: the dispatcher and the
    /// receipt gate see only that interface.
    ///
    /// These heads are SESSION-SCOPED by decision (D1, 2026-10-28): the
    /// expected campaign and character revisions on the wire are this
    /// ledger's per-session counters, seeded at 1 for every epoch and for
    /// every admitted actor. They are NOT the durable checkpoint revisions
    /// of CampaignRevisionReference and MutationReceiptParticipantRevision:
    /// they are counted in memory, they are lost when the host process ends,
    /// and nothing here reads or writes a checkpoint. A host restart is a new
    /// epoch, so a stamp from before it is refused for its epoch before any
    /// head is compared. On a durable route the host attaches the save
    /// revision itself when it records the command; nothing durable goes on
    /// the wire. A head from this ledger must not be stored, compared with a
    /// checkpoint revision, or carried into another session epoch. The
    /// production code that creates and seeds a ledger is not written yet;
    /// any nonzero seed is accepted here.
    ///
    /// One ledger serves exactly one application-session epoch. A new epoch
    /// is a new ledger, so heads can never leak across epochs by reuse.
    ///
    /// Ownership is structural. A character head is advanced only through a
    /// gate-authorized ActorOperationContext, and the actor is taken from
    /// that context's authenticated identity; there is no parameter by which
    /// one player's command could name another player's head. An advance is
    /// refused unless the context's expected heads still equal the current
    /// ones, so a context can pay for at most one advance, and each head a
    /// scope names moves by exactly one.
    ///
    /// The table is bounded by the lobby roster size and never grows from
    /// peer input. A departed actor's head is kept so a rejoin in the same
    /// epoch cannot start below it. When a departed actor's slot is needed
    /// for a newcomer, its head is folded into a floor that every later
    /// admission starts at or above, which keeps that promise without
    /// keeping the slot.
    ///
    /// Host-owned and not synchronized: call it from the one thread that
    /// applies host commands. It reads no clock and has no Steamworks, Unity
    /// or transport dependency.
    /// </summary>
    public sealed class ActorOperationHeadLedger : IHostCommandAuthority
    {
        /// <summary>
        /// At most this many actors are admitted, and at most this many
        /// heads are held, at once.
        /// </summary>
        public const int MaximumActors = FrozenLobbyAdmissionRoster.MaximumMembers;

        public const byte HeadsNoticeVersion = 1;

        /// <summary>Version, epoch, campaign head and actor count.</summary>
        public const int HeadsNoticeHeaderBytes = 1 + 8 + 8 + 1;

        /// <summary>One actor Steam ID and that actor's character head.</summary>
        public const int HeadsNoticeEntryBytes = 8 + 8;

        public const int MaximumHeadsNoticeBytes =
            HeadsNoticeHeaderBytes + MaximumActors * HeadsNoticeEntryBytes;

        private readonly ulong sessionEpoch;
        private readonly ulong[] slotActors = new ulong[MaximumActors];
        private readonly ulong[] slotRevisions = new ulong[MaximumActors];
        private readonly bool[] slotAdmitted = new bool[MaximumActors];
        private ulong campaignRevision;
        private ulong departedCharacterFloor;
        private int admittedCount;

        private ActorOperationHeadLedger(
            ulong sessionEpoch,
            ulong seedCampaignRevision)
        {
            this.sessionEpoch = sessionEpoch;
            campaignRevision = seedCampaignRevision;
        }

        /// <summary>The epoch this ledger was created for. It never changes.</summary>
        public ulong CurrentSessionEpoch => sessionEpoch;

        public ulong CampaignRevision => campaignRevision;

        public int AdmittedActorCount => admittedCount;

        /// <summary>
        /// Start a ledger for one application-session epoch. Zero is the
        /// absent value of both arguments, so neither may be zero: a ledger
        /// without an epoch or a campaign head could only state heads the
        /// gate would refuse anyway.
        /// </summary>
        public static bool TryCreate(
            ulong sessionEpoch,
            ulong seedCampaignRevision,
            out ActorOperationHeadLedger ledger,
            out ActorOperationHeadLedgerFailure failure)
        {
            ledger = null;
            if (sessionEpoch == 0UL)
            {
                failure = ActorOperationHeadLedgerFailure.InvalidSessionEpoch;
                return false;
            }
            if (seedCampaignRevision == 0UL)
            {
                failure = ActorOperationHeadLedgerFailure.InvalidRevision;
                return false;
            }

            ledger = new ActorOperationHeadLedger(
                sessionEpoch,
                seedCampaignRevision);
            failure = ActorOperationHeadLedgerFailure.None;
            return true;
        }

        public bool IsAdmittedActor(ulong steamId)
        {
            int slot = FindSlot(steamId);
            return slot >= 0 && slotAdmitted[slot];
        }

        /// <summary>
        /// The admitted actors of this epoch, in slot order. Nothing is stated
        /// for an actor who left, and the result is a copy the caller may keep.
        /// </summary>
        public ulong[] GetAdmittedActors()
        {
            var admitted = new ulong[admittedCount];
            int count = 0;
            for (int slot = 0; slot < MaximumActors && count < admitted.Length; slot++)
            {
                if (slotAdmitted[slot])
                    admitted[count++] = slotActors[slot];
            }

            return admitted;
        }

        /// <summary>
        /// Admit an actor with the head of its character. An actor that was
        /// in this epoch before resumes from whichever is higher, the head it
        /// left with or the seed, and no admission starts below a head that
        /// was dropped to make room. That floor lifts a newcomer and equally
        /// an actor rejoining into its own kept slot, which may therefore
        /// resume above the head it left with; a head never goes down inside
        /// one epoch. The caller is the host's own admission path:
        /// the actor must already be an authenticated lobby member.
        /// </summary>
        public bool TryAdmit(
            ulong actorSteamId,
            ulong seedCharacterRevision,
            out ActorOperationHeadLedgerFailure failure)
        {
            if (actorSteamId == 0UL)
            {
                failure = ActorOperationHeadLedgerFailure.InvalidActor;
                return false;
            }
            if (seedCharacterRevision == 0UL)
            {
                failure = ActorOperationHeadLedgerFailure.InvalidRevision;
                return false;
            }

            int slot = FindSlot(actorSteamId);
            if (slot >= 0 && slotAdmitted[slot])
            {
                failure = ActorOperationHeadLedgerFailure.DuplicateActor;
                return false;
            }
            if (admittedCount >= MaximumActors)
            {
                failure = ActorOperationHeadLedgerFailure.CapacityExceeded;
                return false;
            }

            ulong revision = seedCharacterRevision;
            if (slot >= 0)
            {
                if (slotRevisions[slot] > revision)
                    revision = slotRevisions[slot];
            }
            else
            {
                slot = TakeSlotForNewcomer();
                if (slot < 0)
                {
                    failure = ActorOperationHeadLedgerFailure.CapacityExceeded;
                    return false;
                }
            }
            if (departedCharacterFloor > revision)
                revision = departedCharacterFloor;

            slotActors[slot] = actorSteamId;
            slotRevisions[slot] = revision;
            slotAdmitted[slot] = true;
            admittedCount++;
            failure = ActorOperationHeadLedgerFailure.None;
            return true;
        }

        /// <summary>
        /// The actor left. It stops being admitted at once, so no further
        /// command of its is authorized and no head is stated for it, but its
        /// last head is kept for a rejoin in this epoch.
        /// </summary>
        public bool TryRevoke(
            ulong actorSteamId,
            out ActorOperationHeadLedgerFailure failure)
        {
            if (actorSteamId == 0UL)
            {
                failure = ActorOperationHeadLedgerFailure.InvalidActor;
                return false;
            }

            int slot = FindSlot(actorSteamId);
            if (slot < 0 || !slotAdmitted[slot])
            {
                failure = ActorOperationHeadLedgerFailure.NotAdmitted;
                return false;
            }

            slotAdmitted[slot] = false;
            admittedCount--;
            failure = ActorOperationHeadLedgerFailure.None;
            return true;
        }

        /// <summary>
        /// The campaign head and the admitted actor's own character head.
        /// False, with both values zero, for anyone who is not admitted, so a
        /// departed actor's kept head is never stated as a current one.
        /// </summary>
        public bool TryGetHeads(
            ulong actorSteamId,
            out ulong campaignRevision,
            out ulong characterRevision)
        {
            campaignRevision = 0UL;
            characterRevision = 0UL;
            int slot = FindSlot(actorSteamId);
            if (slot < 0 || !slotAdmitted[slot])
                return false;

            campaignRevision = this.campaignRevision;
            characterRevision = slotRevisions[slot];
            return true;
        }

        /// <summary>
        /// Advance the head or heads the scope names by exactly one, for the
        /// actor the context authenticated, and return the resulting heads
        /// for the handler's terminal result. A handler calls this from
        /// inside Execute at the point where it applies its mutation: the
        /// receipt gate then re-reads the same heads through this ledger and
        /// records the result only if they agree.
        ///
        /// Everything is checked before anything moves. The context must
        /// belong to this epoch and to an admitted actor, and its expected
        /// heads must still equal the current ones, which is what stops one
        /// authorized operation from advancing a head twice and stops an
        /// operation authorized against an older world from advancing it at
        /// all. A head at its maximum fails closed instead of wrapping to
        /// the reserved zero. On failure nothing changed and both outputs
        /// are zero.
        /// </summary>
        public bool TryAdvance(
            ActorOperationContext context,
            ActorOperationMutationScope scope,
            out ulong campaignRevision,
            out ulong characterRevision,
            out ActorOperationHeadLedgerFailure failure)
        {
            campaignRevision = 0UL;
            characterRevision = 0UL;
            if (context == null)
            {
                failure = ActorOperationHeadLedgerFailure.MissingContext;
                return false;
            }
            if (context.SessionEpoch != sessionEpoch)
            {
                failure = ActorOperationHeadLedgerFailure.SessionEpochMismatch;
                return false;
            }

            int slot = FindSlot(context.AuthenticatedActorSteamId);
            if (slot < 0 || !slotAdmitted[slot])
            {
                failure = ActorOperationHeadLedgerFailure.NotAdmitted;
                return false;
            }
            if (context.ExpectedCampaignRevision != this.campaignRevision)
            {
                failure = ActorOperationHeadLedgerFailure.StaleCampaignRevision;
                return false;
            }
            if (context.ExpectedCharacterRevision != slotRevisions[slot])
            {
                failure = ActorOperationHeadLedgerFailure.StaleCharacterRevision;
                return false;
            }

            bool advanceCampaign;
            bool advanceCharacter;
            switch (scope)
            {
                case ActorOperationMutationScope.Character:
                    advanceCampaign = false;
                    advanceCharacter = true;
                    break;
                case ActorOperationMutationScope.Campaign:
                    advanceCampaign = true;
                    advanceCharacter = false;
                    break;
                case ActorOperationMutationScope.CampaignAndCharacter:
                    advanceCampaign = true;
                    advanceCharacter = true;
                    break;
                case ActorOperationMutationScope.None:
                    // A commit that changed no state advances no head.
                    advanceCampaign = false;
                    advanceCharacter = false;
                    break;
                default:
                    failure = ActorOperationHeadLedgerFailure.InvalidScope;
                    return false;
            }

            if ((advanceCampaign && this.campaignRevision == ulong.MaxValue) ||
                (advanceCharacter && slotRevisions[slot] == ulong.MaxValue))
            {
                failure = ActorOperationHeadLedgerFailure.RevisionExhausted;
                return false;
            }

            if (advanceCampaign)
                this.campaignRevision++;
            if (advanceCharacter)
                slotRevisions[slot]++;

            campaignRevision = this.campaignRevision;
            characterRevision = slotRevisions[slot];
            failure = ActorOperationHeadLedgerFailure.None;
            return true;
        }

        /// <summary>
        /// The host's statement of the current heads, for clients to stamp
        /// their next commands with: version, epoch, campaign head, actor
        /// count, then one (actor, character head) pair per admitted actor in
        /// ascending actor order. Integers are little-endian. The same ledger
        /// state always encodes to the same bytes. Departed actors are not
        /// listed. No opcode carries this record yet.
        /// </summary>
        public byte[] EncodeHeadsNotice()
        {
            var actors = new ulong[admittedCount];
            var revisions = new ulong[admittedCount];
            int next = 0;
            for (int slot = 0; slot < MaximumActors; slot++)
            {
                if (!slotAdmitted[slot])
                    continue;

                actors[next] = slotActors[slot];
                revisions[next] = slotRevisions[slot];
                next++;
            }
            Array.Sort(actors, revisions);

            var notice = new byte[
                HeadsNoticeHeaderBytes + next * HeadsNoticeEntryBytes];
            notice[0] = HeadsNoticeVersion;
            WriteUInt64(notice, 1, sessionEpoch);
            WriteUInt64(notice, 9, campaignRevision);
            notice[17] = (byte)next;
            int offset = HeadsNoticeHeaderBytes;
            for (int index = 0; index < next; index++)
            {
                WriteUInt64(notice, offset, actors[index]);
                WriteUInt64(notice, offset + 8, revisions[index]);
                offset += HeadsNoticeEntryBytes;
            }

            return notice;
        }

        /// <summary>
        /// Decode a heads notice, accepting only the one canonical encoding:
        /// exact length for the stated actor count, a known version, no zero
        /// epoch, head or actor, and actors strictly ascending, which also
        /// excludes a duplicate. Nothing is returned for a notice that fails
        /// any check, so a receiver cannot stamp from half of one.
        /// </summary>
        public static bool TryDecodeHeadsNotice(
            byte[] notice,
            out ActorOperationHeadsNotice heads,
            out ActorOperationHeadsNoticeFailure failure)
        {
            heads = null;
            if (notice == null)
            {
                failure = ActorOperationHeadsNoticeFailure.MissingNotice;
                return false;
            }
            if (notice.Length < HeadsNoticeHeaderBytes)
            {
                failure = ActorOperationHeadsNoticeFailure.Truncated;
                return false;
            }
            if (notice[0] != HeadsNoticeVersion)
            {
                failure = ActorOperationHeadsNoticeFailure.UnsupportedVersion;
                return false;
            }

            ulong sessionEpoch = ReadUInt64(notice, 1);
            if (sessionEpoch == 0UL)
            {
                failure = ActorOperationHeadsNoticeFailure.InvalidSessionEpoch;
                return false;
            }
            ulong campaignRevision = ReadUInt64(notice, 9);
            if (campaignRevision == 0UL)
            {
                failure =
                    ActorOperationHeadsNoticeFailure.InvalidCampaignRevision;
                return false;
            }

            int count = notice[17];
            if (count > MaximumActors)
            {
                failure = ActorOperationHeadsNoticeFailure.TooManyActors;
                return false;
            }
            int expectedLength =
                HeadsNoticeHeaderBytes + count * HeadsNoticeEntryBytes;
            if (notice.Length < expectedLength)
            {
                failure = ActorOperationHeadsNoticeFailure.Truncated;
                return false;
            }
            if (notice.Length > expectedLength)
            {
                failure = ActorOperationHeadsNoticeFailure.TrailingData;
                return false;
            }

            var actors = new ulong[count];
            var revisions = new ulong[count];
            int offset = HeadsNoticeHeaderBytes;
            for (int index = 0; index < count; index++)
            {
                ulong actor = ReadUInt64(notice, offset);
                ulong revision = ReadUInt64(notice, offset + 8);
                if (actor == 0UL)
                {
                    failure = ActorOperationHeadsNoticeFailure.InvalidActor;
                    return false;
                }
                if (revision == 0UL)
                {
                    failure =
                        ActorOperationHeadsNoticeFailure.InvalidCharacterRevision;
                    return false;
                }
                if (index > 0 && actor <= actors[index - 1])
                {
                    failure = ActorOperationHeadsNoticeFailure.NonCanonicalOrder;
                    return false;
                }

                actors[index] = actor;
                revisions[index] = revision;
                offset += HeadsNoticeEntryBytes;
            }

            heads = new ActorOperationHeadsNotice(
                sessionEpoch,
                campaignRevision,
                actors,
                revisions);
            failure = ActorOperationHeadsNoticeFailure.None;
            return true;
        }

        public static string GetDiagnosticCode(
            ActorOperationHeadLedgerFailure failure)
        {
            switch (failure)
            {
                case ActorOperationHeadLedgerFailure.None:
                    return "actor_operation_head_ledger.none";
                case ActorOperationHeadLedgerFailure.InvalidSessionEpoch:
                    return "actor_operation_head_ledger.invalid_session_epoch";
                case ActorOperationHeadLedgerFailure.InvalidRevision:
                    return "actor_operation_head_ledger.invalid_revision";
                case ActorOperationHeadLedgerFailure.InvalidActor:
                    return "actor_operation_head_ledger.invalid_actor";
                case ActorOperationHeadLedgerFailure.DuplicateActor:
                    return "actor_operation_head_ledger.duplicate_actor";
                case ActorOperationHeadLedgerFailure.CapacityExceeded:
                    return "actor_operation_head_ledger.capacity_exceeded";
                case ActorOperationHeadLedgerFailure.NotAdmitted:
                    return "actor_operation_head_ledger.not_admitted";
                case ActorOperationHeadLedgerFailure.MissingContext:
                    return "actor_operation_head_ledger.missing_context";
                case ActorOperationHeadLedgerFailure.SessionEpochMismatch:
                    return "actor_operation_head_ledger.session_epoch_mismatch";
                case ActorOperationHeadLedgerFailure.StaleCampaignRevision:
                    return "actor_operation_head_ledger.stale_campaign_revision";
                case ActorOperationHeadLedgerFailure.StaleCharacterRevision:
                    return "actor_operation_head_ledger.stale_character_revision";
                case ActorOperationHeadLedgerFailure.InvalidScope:
                    return "actor_operation_head_ledger.invalid_scope";
                case ActorOperationHeadLedgerFailure.RevisionExhausted:
                    return "actor_operation_head_ledger.revision_exhausted";
                default:
                    return "actor_operation_head_ledger.unknown";
            }
        }

        public static string GetDiagnosticCode(
            ActorOperationHeadsNoticeFailure failure)
        {
            switch (failure)
            {
                case ActorOperationHeadsNoticeFailure.None:
                    return "actor_operation_heads_notice.none";
                case ActorOperationHeadsNoticeFailure.MissingNotice:
                    return "actor_operation_heads_notice.missing_notice";
                case ActorOperationHeadsNoticeFailure.Truncated:
                    return "actor_operation_heads_notice.truncated";
                case ActorOperationHeadsNoticeFailure.UnsupportedVersion:
                    return "actor_operation_heads_notice.unsupported_version";
                case ActorOperationHeadsNoticeFailure.InvalidSessionEpoch:
                    return "actor_operation_heads_notice.invalid_session_epoch";
                case ActorOperationHeadsNoticeFailure.InvalidCampaignRevision:
                    return "actor_operation_heads_notice.invalid_campaign_revision";
                case ActorOperationHeadsNoticeFailure.TooManyActors:
                    return "actor_operation_heads_notice.too_many_actors";
                case ActorOperationHeadsNoticeFailure.TrailingData:
                    return "actor_operation_heads_notice.trailing_data";
                case ActorOperationHeadsNoticeFailure.InvalidActor:
                    return "actor_operation_heads_notice.invalid_actor";
                case ActorOperationHeadsNoticeFailure.InvalidCharacterRevision:
                    return "actor_operation_heads_notice.invalid_character_revision";
                case ActorOperationHeadsNoticeFailure.NonCanonicalOrder:
                    return "actor_operation_heads_notice.non_canonical_order";
                default:
                    return "actor_operation_heads_notice.unknown";
            }
        }

        private int FindSlot(ulong actorSteamId)
        {
            if (actorSteamId == 0UL)
                return -1;

            for (int slot = 0; slot < MaximumActors; slot++)
            {
                if (slotActors[slot] == actorSteamId)
                    return slot;
            }

            return -1;
        }

        /// <summary>
        /// A never-used slot if there is one; otherwise the departed actor
        /// with the lowest kept head gives up its slot, and that head joins
        /// the floor so its owner still cannot rejoin below it. Choosing the
        /// lowest keeps the floor as low as the promise allows.
        /// </summary>
        private int TakeSlotForNewcomer()
        {
            int departed = -1;
            for (int slot = 0; slot < MaximumActors; slot++)
            {
                if (slotActors[slot] == 0UL)
                    return slot;
                if (!slotAdmitted[slot] &&
                    (departed < 0 ||
                     slotRevisions[slot] < slotRevisions[departed]))
                {
                    departed = slot;
                }
            }

            if (departed >= 0 &&
                slotRevisions[departed] > departedCharacterFloor)
            {
                departedCharacterFloor = slotRevisions[departed];
            }

            return departed;
        }

        private static void WriteUInt64(byte[] buffer, int offset, ulong value)
        {
            for (int index = 0; index < 8; index++)
                buffer[offset + index] = (byte)(value >> (8 * index));
        }

        private static ulong ReadUInt64(byte[] buffer, int offset)
        {
            ulong value = 0UL;
            for (int index = 0; index < 8; index++)
                value |= (ulong)buffer[offset + index] << (8 * index);
            return value;
        }
    }
}
