using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What <see cref="PresentationShadowReceiver.Accept"/> did with one frame.
    /// The receiver applies nothing, so no answer changes what is on screen:
    /// a frame is only checkpointed, counted or refused.
    /// </summary>
    public enum PresentationShadowOutcome : byte
    {
        /// <summary>The unset value. Accept never answers it.</summary>
        None = 0,

        /// <summary>
        /// The frame is outside the codec's length bounds, or the codec refused
        /// it. Nothing was read past the frame and nothing changed.
        /// </summary>
        Malformed = 1,

        /// <summary>The frame names a session epoch other than the current one.</summary>
        WrongEpoch = 2,

        /// <summary>
        /// A sender beyond the owner table's size. It is refused, not admitted
        /// in place of another sender.
        /// </summary>
        NoRoom = 3,

        /// <summary>Over the sender's frame bound for this second: dropped and counted.</summary>
        FrameLimited = 4,

        /// <summary>An opening over the sender's opening bound for this minute: dropped and counted.</summary>
        OpeningLimited = 5,

        /// <summary>
        /// An opening was checkpointed. A presentation the sender still had
        /// open was let go first, and its summary is the released one.
        /// </summary>
        Opened = 6,

        /// <summary>The checkpoint reduced the command.</summary>
        Applied = 7,

        /// <summary>The command's sequence is the floor: it was already taken.</summary>
        Duplicate = 8,

        /// <summary>The command's sequence is below the floor.</summary>
        Behind = 9,

        /// <summary>
        /// The command is not the next one, so a command before it never
        /// arrived. The checkpoint stays at its floor.
        /// </summary>
        Gap = 10,

        /// <summary>
        /// The checkpoint refused the command: it names another presentation
        /// or epoch, follows the end, or opens a presentation twice. A frame
        /// without an authenticated sender, and an opening of a presentation
        /// its sender already let go, are refused the same way.
        /// </summary>
        Refused = 11,

        /// <summary>
        /// No presentation of this sender is open: its opening was missed, as
        /// by a peer that joined late, or never sent.
        /// </summary>
        Unknown = 12,

        /// <summary>
        /// The presentation's end was taken, also after a gap, and its summary
        /// is the released one.
        /// </summary>
        Closed = 13,

        /// <summary>
        /// The command names a session member who is not a current member of
        /// the session: neither the sender, nor a member the caller listed, or
        /// the caller listed no one. It is refused before the checkpoint is
        /// consulted, so nothing of it is recorded and its sequence is not
        /// consumed. A frame carries one command, so the frame is dropped as a
        /// whole; the sender's presentation stays open and the refusal is
        /// counted on it.
        /// </summary>
        NotMember = 14
    }

    /// <summary>Why a receiver let go of a presentation's checkpoint.</summary>
    public enum PresentationShadowRelease : byte
    {
        None = 0,
        /// <summary>Its own end arrived.</summary>
        Ended = 1,
        /// <summary>Its owner opened another presentation.</summary>
        Superseded = 2,
        /// <summary>A frame of its owner arrived from a world generation other than the one it opened in.</summary>
        WorldChanged = 3,
        /// <summary>A frame of its owner arrived under a session epoch other than the one it opened in.</summary>
        EpochChanged = 4,
        /// <summary>Its owner was released.</summary>
        OwnerLeft = 5,
        /// <summary>The session ended, or another began.</summary>
        Cleared = 6,
        /// <summary>A proven successor process incarnation took ownership.</summary>
        IncarnationChanged = 7
    }

    /// <summary>
    /// The account of one presentation a receiver checkpointed, written once,
    /// when the receiver lets the presentation go. The counts are of frames
    /// that named the presentation while it was open, its opening included.
    /// </summary>
    public readonly struct PresentationShadowSummary
    {
        /// <summary>The authenticated sender whose presentation it was.</summary>
        public readonly ulong OwnerSteamId;

        public readonly uint PresentationId;
        public readonly string ScriptName;
        public readonly PresentationShadowRelease Release;

        /// <summary>The code its end carried; zero when it was let go without one.</summary>
        public readonly ushort EndCauseCode;

        public readonly uint SequenceFloor;
        public readonly float OpenSeconds;
        public readonly int Applied;
        public readonly int Duplicates;
        public readonly int Behind;
        public readonly int Gaps;
        public readonly int Refused;

        /// <summary>Frames of its owner dropped by a bound while it was open.</summary>
        public readonly int Dropped;

        /// <summary>Frames that named it and that the applier policy would apply here (shadow only).</summary>
        public readonly int Permitted;

        /// <summary>Frames that named it and that the applier policy withheld.</summary>
        public readonly int Withheld;

        /// <summary>
        /// The cleanup restores (obligation kinds, at most the table's
        /// twenty-three) the permitted frames of this presentation recorded.
        /// Shadow only: nothing was applied, so nothing needed restoring.
        /// </summary>
        public readonly int CleanupRecorded;

        /// <summary>
        /// The cleanup restores discharged when the presentation was let go.
        /// Each restore is discharged once, so this equals
        /// <see cref="CleanupRecorded"/> unless the discharge was refused.
        /// </summary>
        public readonly int CleanupDischarged;

        internal PresentationShadowSummary(
            ulong ownerSteamId,
            uint presentationId,
            string scriptName,
            PresentationShadowRelease release,
            ushort endCauseCode,
            uint sequenceFloor,
            float openSeconds,
            int applied,
            int duplicates,
            int behind,
            int gaps,
            int refused,
            int dropped,
            int permitted,
            int withheld,
            int cleanupRecorded,
            int cleanupDischarged)
        {
            OwnerSteamId = ownerSteamId;
            PresentationId = presentationId;
            ScriptName = scriptName ?? "";
            Release = release;
            EndCauseCode = endCauseCode;
            SequenceFloor = sequenceFloor;
            OpenSeconds = openSeconds;
            Applied = applied;
            Duplicates = duplicates;
            Behind = behind;
            Gaps = gaps;
            Refused = refused;
            Dropped = dropped;
            Permitted = permitted;
            Withheld = withheld;
            CleanupRecorded = cleanupRecorded;
            CleanupDischarged = cleanupDischarged;
        }

        /// <summary>True for the default value, which names no presentation.</summary>
        public bool IsEmpty
        {
            get { return PresentationId == 0U; }
        }

        /// <summary>The same account with one more verdict counted for the frame that ends it.</summary>
        internal PresentationShadowSummary WithVerdict(bool permitted)
        {
            int allowed = permitted && Permitted < int.MaxValue ? Permitted + 1 : Permitted;
            int withheld = !permitted && Withheld < int.MaxValue ? Withheld + 1 : Withheld;
            return new PresentationShadowSummary(
                OwnerSteamId,
                PresentationId,
                ScriptName,
                Release,
                EndCauseCode,
                SequenceFloor,
                OpenSeconds,
                Applied,
                Duplicates,
                Behind,
                Gaps,
                Refused,
                Dropped,
                allowed,
                withheld,
                CleanupRecorded,
                CleanupDischarged);
        }

        /// <summary>
        /// One line for a log: what was received, how it ended, nothing
        /// applied. The script name is the sender's, so it is escaped: no
        /// received string can start a line or reorder one.
        /// </summary>
        public string Describe()
        {
            return "presentation " + PresentationId + " '" + PresentationShadowText.Printable(ScriptName) + "' " +
                   PresentationShadowText.DescribeRelease(Release, EndCauseCode) +
                   " after " + PresentationShadowText.Seconds(OpenSeconds) +
                   ": floor " + SequenceFloor +
                   ", applied " + Applied +
                   ", duplicates " + Duplicates +
                   ", behind " + Behind +
                   ", gaps " + Gaps +
                   ", refused " + Refused +
                   ", dropped " + Dropped +
                   ", permitted " + Permitted +
                   ", withheld " + Withheld +
                   ", cleanup recorded " + CleanupRecorded +
                   ", discharged " + CleanupDischarged;
        }
    }

    /// <summary>
    /// The receiving half of the presentation command lane in shadow mode: it
    /// validates each frame, keeps a checkpoint of every open presentation and
    /// counts what it saw, and applies nothing.
    ///
    /// <list type="bullet">
    /// <item>Every frame is decoded whole, by the codec's bounded reads, before
    /// anything here changes. A frame of another session epoch is refused.</item>
    /// <item>The table is keyed by the authenticated transport sender, never by
    /// a value read from a frame, and each sender has one open presentation at
    /// most. Its checkpoint is made for that sender, so a frame can only ever
    /// reach the checkpoint of the peer that sent it, and the checkpoint itself
    /// refuses another owner, epoch or presentation.</item>
    /// <item>The table holds <see cref="MaximumOwners"/> senders and refuses
    /// one more. A sender is held to <see cref="MaximumFramesPerSecond"/>
    /// frames a second and <see cref="MaximumOpeningsPerMinute"/> openings a
    /// minute; what exceeds that is dropped and counted, whatever the sender
    /// claims about its own rate.</item>
    /// <item>A command names a session member in two ways, the member part of
    /// the ten kinds that carry it and the roster of the formation. Every
    /// member it names must be the sender or one of the session members the
    /// caller lists, and a command that names anyone else is refused before
    /// the checkpoint is consulted. The vocabulary cannot tell whether a
    /// member id belongs to the session; this is where the receiver does, and
    /// it holds no roster of its own: the caller reads the membership from the
    /// transport for each frame and the receiver keeps none of it.</item>
    /// <item>The checkpoints are contiguous, the form for a reliable ordered
    /// channel: a missing command is a gap, and an end is taken even after a
    /// gap, because refusing it would keep the presentation open here.</item>
    /// <item>A sender's presentation is let go at its end, when the sender
    /// opens another, when a frame of the sender arrives from another world
    /// generation or epoch, when the sender is forgotten and when the table is
    /// cleared. Each of these hands back the presentation's summary once.</item>
    /// <item>Presentation ids count from one in each sender incarnation and
    /// session epoch and are never reused there, so the receiver remembers the
    /// highest id each sender let go and refuses an opening at or below it. A
    /// world change keeps the mark, a new epoch starts it again, and a proven
    /// successor nonce starts a new incarnation while a replacement transport
    /// object with the same nonce keeps the mark.</item>
    /// </list>
    ///
    /// It reads no clock, log, engine or transport: the caller passes the time
    /// and the session facts and reports what it is told.
    /// </summary>
    public sealed class PresentationShadowReceiver
    {
        /// <summary>
        /// The most senders the table holds: a party has at most four players,
        /// so a receiver hears at most three. The fourth place is spare.
        /// </summary>
        public const int MaximumOwners = 4;

        /// <summary>
        /// The frames one sender may deliver in one second. The emitter spends
        /// at most <see cref="PresentationShadowEmitter.MaximumSendsPerSecond"/>
        /// sends in a second, one per member a frame goes to, so a receiver
        /// gets at most that many of its frames in a second, openings and ends
        /// of further presentations aside; this bound is far above that, so a
        /// backlog delivered at once is not cut short unless it is large, and
        /// it still bounds a sender that ignores its own cap.
        /// </summary>
        public const int MaximumFramesPerSecond = 64;

        /// <summary>
        /// The presentations one sender may open in one minute: twice the
        /// emitter's own bound, so openings that straddle the two sides'
        /// windows are not refused.
        /// </summary>
        public const int MaximumOpeningsPerMinute = 24;

        public const float FrameWindowSeconds = 1f;
        public const float OpeningWindowSeconds = 60f;

        private sealed class Entry
        {
            public float FrameWindowStartedAt;
            public int FramesInWindow;
            public float OpeningWindowStartedAt;
            public int OpeningsInWindow;
            public PresentationCheckpointState Checkpoint;

            // The cleanup ledger of the open presentation record. It is made
            // with the record and discharged by Let, the one place a record
            // is let go, so a successor never shares it.
            public PresentationCleanupLedger Cleanup;

            // What the native applier has put on this machine's screen for the
            // open presentation record: made with the record, closed by the
            // restore the ledger's first end runs, and dropped with the record.
            // Null while no applier is attached.
            public PresentationNativeApplied Native;

            // The highest presentation id this sender let go in an epoch, and
            // that epoch. Ids count from one in an epoch and are never reused
            // in it, so an opening at or below the mark is a replay of a
            // presentation that already ran.
            public ulong SenderNonce;
            public uint ClosedPresentationId;
            public ulong ClosedEpoch;

            public ulong WorldGeneration;
            public string ScriptName;
            public float OpenedAt;
            public int Applied;
            public int Duplicates;
            public int Behind;
            public int Gaps;
            public int Refused;
            public int Dropped;
            public int Permitted;
            public int Withheld;
        }

        // The authenticated sender of each place, zero where the place is free.
        private readonly ulong[] owners = new ulong[MaximumOwners];
        private readonly Entry[] entries = new Entry[MaximumOwners];

        // Every frame's verdict of the applier policy, counted by reason since
        // the receiver was made. Nothing reads these to apply anything.
        private readonly int[] verdicts = new int[PresentationApplierPolicy.ReasonCount];

        // Every summary's outcome, counted by outcome since the receiver was made.
        private readonly int[] summaryOutcomes = new int[SummaryOutcomeCount];

        /// <summary>The number of summary outcomes, for a count per outcome.</summary>
        public const int SummaryOutcomeCount = 10;

        // The catalog's applier switch for a script. Production passes none and
        // gets the policy's seam; a test may pass its own to exercise the
        // permitted path, since nothing is applied either way.
        private readonly Func<string, bool> catalogSwitchOn;

        // The first native applier, or null: without one nothing is ever applied,
        // whatever the switch says. With one, a command the checkpoint took and the
        // policy permitted is handed to it after its restore is recorded, and each
        // end of a presentation runs its restore between the ledger's first end and
        // the discharge.
        private readonly PresentationNativeApplier applier;

        /// <summary>A receiver that reads the policy's catalog switch.</summary>
        public PresentationShadowReceiver()
            : this(null)
        {
        }

        /// <summary>
        /// A receiver with its catalog switch given by the caller, or the
        /// policy's own when null, and no applier: the switch decides only the
        /// applier verdict, so it changes what is counted and recorded, never
        /// what is applied.
        /// </summary>
        public PresentationShadowReceiver(Func<string, bool> catalogSwitch)
            : this(catalogSwitch, null)
        {
        }

        /// <summary>
        /// A receiver whose permitted commands are applied by
        /// <paramref name="nativeApplier"/>, or by none when it is null. A
        /// cutscene's switch is off in every shipped catalog row, so the applier
        /// is asked about no command until a row turns it on.
        /// </summary>
        public PresentationShadowReceiver(Func<string, bool> catalogSwitch, PresentationNativeApplier nativeApplier)
        {
            catalogSwitchOn = catalogSwitch ?? PresentationApplierPolicy.CatalogSwitchOn;
            applier = nativeApplier;
        }

        /// <summary>The number of senders the table holds.</summary>
        public int OwnerCount
        {
            get
            {
                int count = 0;
                for (int index = 0; index < MaximumOwners; index++)
                {
                    if (owners[index] != 0UL)
                        count++;
                }

                return count;
            }
        }

        /// <summary>
        /// Take one frame. <paramref name="senderSteamId"/> is the
        /// authenticated transport sender and <paramref name="senderNonce"/>
        /// is its proven current transport nonce; <paramref name="sessionEpoch"/> and
        /// <paramref name="worldGeneration"/> are the receiver's current ones;
        /// the frame is the <paramref name="count"/> bytes at
        /// <paramref name="offset"/>. <paramref name="sessionMembers"/> are the
        /// session members the transport found for this frame besides the
        /// sender, who is a member by being authenticated: this machine's own
        /// player and the admitted peers. The receiver reads the list and
        /// keeps none of it; a null or empty list names no one, so a command
        /// that names a member is then refused unless it names the sender.
        /// <paramref name="command"/> is the decoded
        /// command, or null when the frame was malformed. When a presentation
        /// was let go, <paramref name="released"/> is its summary; otherwise it
        /// is empty. At most one presentation is let go per frame.
        /// Every frame also gets a verdict from <see cref="PresentationApplierPolicy"/>,
        /// counted here and never applied; the answer is unchanged by it.
        /// </summary>
        public PresentationShadowOutcome Accept(
            ulong senderSteamId,
            ulong senderNonce,
            ulong sessionEpoch,
            ulong worldGeneration,
            byte[] data,
            int offset,
            int count,
            float now,
            ulong[] sessionMembers,
            out PresentationCommand command,
            out PresentationShadowSummary released)
        {
            Entry prior = EntryOf(senderSteamId);
            PresentationCheckpointState priorRecord = prior == null ? null : prior.Checkpoint;
            ulong priorWorld = prior == null ? 0UL : prior.WorldGeneration;
            string priorScript = prior == null ? null : prior.ScriptName;

            PresentationShadowOutcome outcome = AcceptFrame(
                senderSteamId,
                senderNonce,
                sessionEpoch,
                worldGeneration,
                data,
                offset,
                count,
                now,
                sessionMembers,
                out command,
                out released);
            Judge(senderSteamId, worldGeneration, priorRecord, priorWorld, priorScript, outcome, command, ref released);
            return outcome;
        }

        /// <summary>
        /// The count of frames the applier policy gave one verdict, since the
        /// receiver was made. Every frame is counted once, under one reason.
        /// </summary>
        public int VerdictCount(PresentationApplierReason reason)
        {
            int index = (int)reason;
            return index < 0 || index >= verdicts.Length ? 0 : verdicts[index];
        }

        private PresentationShadowOutcome AcceptFrame(
            ulong senderSteamId,
            ulong senderNonce,
            ulong sessionEpoch,
            ulong worldGeneration,
            byte[] data,
            int offset,
            int count,
            float now,
            ulong[] sessionMembers,
            out PresentationCommand command,
            out PresentationShadowSummary released)
        {
            command = null;
            released = default(PresentationShadowSummary);

            // The length is bounded before the codec runs, and the codec reads
            // nothing outside the range and refuses anything it does not
            // consume exactly, so nothing below sees an undecoded byte.
            if (count < PresentationCommandCodec.HeaderBytes ||
                count > PresentationCommandCodec.MaximumFrameBytes)
            {
                return PresentationShadowOutcome.Malformed;
            }

            PresentationCommand decoded;
            if (!PresentationCommandCodec.TryDecode(data, offset, count, out decoded))
                return PresentationShadowOutcome.Malformed;

            command = decoded;
            PresentationCommandHeader header = decoded.Header;
            if (sessionEpoch == 0UL || header.SessionEpoch != sessionEpoch)
                return PresentationShadowOutcome.WrongEpoch;
            if (senderSteamId == 0UL || senderNonce == 0UL)
                return PresentationShadowOutcome.Refused;

            int index = IndexOf(senderSteamId);
            if (index < 0)
            {
                index = IndexOf(0UL);
                if (index < 0)
                    return PresentationShadowOutcome.NoRoom;

                owners[index] = senderSteamId;
                entries[index] = new Entry();
            }

            Entry entry = entries[index];
            if (!Take(ref entry.FrameWindowStartedAt, ref entry.FramesInWindow, now,
                    FrameWindowSeconds, MaximumFramesPerSecond))
            {
                if (entry.Checkpoint != null)
                    Bump(ref entry.Dropped);
                return PresentationShadowOutcome.FrameLimited;
            }

            if (entry.Checkpoint != null &&
                (entry.Checkpoint.SessionEpoch != sessionEpoch ||
                 entry.WorldGeneration != worldGeneration))
            {
                bool epochChanged = entry.Checkpoint.SessionEpoch != sessionEpoch;
                released = Let(
                    index,
                    epochChanged
                        ? PresentationShadowRelease.EpochChanged
                        : PresentationShadowRelease.WorldChanged,
                    0,
                    epochChanged ? PresentationEndCause.EpochChanged : PresentationEndCause.Load,
                    now);
            }

            bool opening = decoded.Kind == PresentationCommandKind.SessionBegin &&
                (entry.SenderNonce != senderNonce || entry.Checkpoint == null ||
                 entry.Checkpoint.PresentationId != header.PresentationId);
            if (opening && !Take(ref entry.OpeningWindowStartedAt, ref entry.OpeningsInWindow, now,
                    OpeningWindowSeconds, MaximumOpeningsPerMinute))
            {
                if (entry.Checkpoint != null)
                    Bump(ref entry.Dropped);
                return PresentationShadowOutcome.OpeningLimited;
            }

            // The caller passes only a nonce already proven current by the
            // transport. A nonce value identifies replay state; the caller's
            // exact lifetime token is checked immediately before this method,
            // but replacing the transport object alone does not reset the mark.
            if (entry.SenderNonce != senderNonce)
            {
                if (entry.SenderNonce != 0UL && entry.Checkpoint != null)
                {
                    released = Let(index, PresentationShadowRelease.IncarnationChanged, 0,
                        PresentationEndCause.OwnerLeft, now);
                }

                entry.SenderNonce = senderNonce;
                entry.ClosedPresentationId = 0U;
                entry.ClosedEpoch = 0UL;
            }

            // The frame is judged by what it names before the checkpoint is
            // consulted: a command that names a member who is not in this
            // machine's session is never recorded, so it cannot fill a set with
            // an identity the session does not hold, and it consumes no
            // sequence number. It is counted on the presentation it was meant
            // for, the way a command the checkpoint refuses is.
            if (TryFindOutsideMember(decoded, senderSteamId, sessionMembers, out ulong _))
            {
                if (entry.Checkpoint != null)
                    Bump(ref entry.Refused);
                return PresentationShadowOutcome.NotMember;
            }

            // An opening of the presentation that is open already is an
            // ordinary command of it, and the checkpoint answers it.
            if (decoded.Kind == PresentationCommandKind.SessionBegin &&
                (entry.Checkpoint == null ||
                 entry.Checkpoint.PresentationId != header.PresentationId))
            {
                return Open(index, senderSteamId, decoded, worldGeneration, now, ref released);
            }

            PresentationCheckpointState open = entry.Checkpoint;
            if (open == null)
                return PresentationShadowOutcome.Unknown;

            PresentationApply answer = open.Apply(senderSteamId, decoded);
            if (decoded.Kind == PresentationCommandKind.SessionEnd &&
                header.PresentationId == open.PresentationId &&
                (answer == PresentationApply.Applied || answer == PresentationApply.Gap))
            {
                if (answer == PresentationApply.Applied)
                    Bump(ref entry.Applied);
                else
                    Bump(ref entry.Gaps);

                released = Let(index, PresentationShadowRelease.Ended, decoded.Id,
                    CleanupCauseOf(decoded.Id), now);
                return PresentationShadowOutcome.Closed;
            }

            switch (answer)
            {
                case PresentationApply.Applied:
                    Bump(ref entry.Applied);
                    return PresentationShadowOutcome.Applied;
                case PresentationApply.Duplicate:
                    Bump(ref entry.Duplicates);
                    return PresentationShadowOutcome.Duplicate;
                case PresentationApply.Stale:
                    Bump(ref entry.Behind);
                    return PresentationShadowOutcome.Behind;
                case PresentationApply.Gap:
                    Bump(ref entry.Gaps);
                    return PresentationShadowOutcome.Gap;
                default:
                    Bump(ref entry.Refused);
                    return PresentationShadowOutcome.Refused;
            }
        }

        /// <summary>
        /// Let a released sender go: its presentation, if one is open, and its
        /// place. True when the sender held a place. Called for a visible leave
        /// and for a silent loss alike.
        /// </summary>
        /// <summary>
        /// Let a released sender go. <paramref name="cause"/> is the cleanup
        /// cause the release names: a departure is OwnerLeft, and the peer
        /// release hub passes the cause of the reason it was given.
        /// </summary>
        public bool Forget(ulong ownerSteamId, float now, out PresentationShadowSummary released,
            PresentationEndCause cause = PresentationEndCause.OwnerLeft)
        {
            released = default(PresentationShadowSummary);
            int index = ownerSteamId == 0UL ? -1 : IndexOf(ownerSteamId);
            if (index < 0)
                return false;

            Entry entry = entries[index];
            if (entry != null && entry.Checkpoint != null)
                released = Let(index, PresentationShadowRelease.OwnerLeft, 0, cause, now);

            owners[index] = 0UL;
            entries[index] = null;
            return true;
        }

        /// <summary>
        /// Empty the table at a session boundary. The summary of every open
        /// presentation is written to <paramref name="released"/>, which needs
        /// <see cref="MaximumOwners"/> places to take them all; the number
        /// written is returned.
        /// </summary>
        public int Clear(float now, PresentationShadowSummary[] released)
        {
            return ClearCaused(PresentationEndCause.LobbyExit, now, released);
        }

        /// <summary><see cref="Clear"/> with the cleanup cause the caller knows.</summary>
        internal int ClearCaused(PresentationEndCause cause, float now, PresentationShadowSummary[] released)
        {
            int written = 0;
            for (int place = 0; place < MaximumOwners; place++)
            {
                Entry entry = entries[place];
                if (entry != null && entry.Checkpoint != null)
                {
                    PresentationShadowSummary summary =
                        Let(place, PresentationShadowRelease.Cleared, 0, cause, now);
                    if (released != null && written < released.Length)
                        released[written++] = summary;
                }

                owners[place] = 0UL;
                entries[place] = null;
            }

            return written;
        }

        // The cleanup of the intro skip attempt granted on this machine: one ledger per grant, owing the
        // control restore while the local input is held. Discharged once, by the cause that ends the grant.
        private PresentationCleanupLedger skipCleanup;

        /// <summary>
        /// Open the skip attempt's cleanup ledger when a grant is taken on this machine. Returns false, and
        /// changes nothing, while a grant's ledger is still open.
        /// </summary>
        public bool OpenSkipCleanup()
        {
            if (skipCleanup != null)
                return false;

            var ledger = new PresentationCleanupLedger();
            if (!ledger.AccrueFor(PresentationCommandKind.SessionBegin))
                return false;

            skipCleanup = ledger;
            return true;
        }

        /// <summary>
        /// Discharge the open skip attempt's cleanup once, for the cause that ends it. A cause that names
        /// nothing, or no open ledger, discharges nothing and keeps the ledger open. Returns the number of
        /// restores discharged.
        /// </summary>
        public int DischargeSkipCleanup(PresentationEndCause cause)
        {
            PresentationCleanupLedger ledger = skipCleanup;
            if (ledger == null || !PresentationEndCauses.IsDefined(cause))
                return 0;

            skipCleanup = null;
            return DischargeCleanup(ledger, cause);
        }

        /// <summary>Whether a skip attempt's cleanup is still owed on this machine.</summary>
        public bool SkipCleanupOpen
        {
            get { return skipCleanup != null; }
        }

        /// <summary>The open presentation of a sender: its id and sequence floor.</summary>
        public bool TryGetOpen(ulong ownerSteamId, out uint presentationId, out uint sequenceFloor)
        {
            presentationId = 0U;
            sequenceFloor = 0U;
            PresentationCheckpointState open = OpenOf(ownerSteamId);
            if (open == null)
                return false;

            presentationId = open.PresentationId;
            sequenceFloor = open.SequenceFloor;
            return true;
        }

        /// <summary>
        /// The summary commands of a sender's open presentation, as its
        /// checkpoint writes them; false when the sender has none open.
        /// </summary>
        public bool TrySummarize(ulong ownerSteamId, PresentationCommand[] buffer, out int count)
        {
            count = 0;
            PresentationCheckpointState open = OpenOf(ownerSteamId);
            return open != null && open.TrySummarize(buffer, out count);
        }

        /// <summary>The count of summaries that had one outcome, since the receiver was made.</summary>
        public int SummaryCount(PresentationSummaryOutcome outcome)
        {
            int index = (int)outcome;
            return index < 0 || index >= summaryOutcomes.Length ? 0 : summaryOutcomes[index];
        }

        /// <summary>
        /// Take a late joiner's restore: one owner's summary of an open
        /// presentation, sent to this machine. The sender is the authenticated
        /// transport sender and must be the owner the envelope names; the
        /// session epoch and every command's presentation must agree; no
        /// command may name a session member this machine does not see; and the
        /// sender must have no open presentation here. Only then is the
        /// summary checked by <see cref="PresentationCheckpointState.TryRestore"/>
        /// into a new record, with its cleanup obligations recorded the way a
        /// live frame's would be. Any refusal leaves the table as it was.
        /// Nothing is applied: the verdicts of the applier policy are not
        /// counted here, since a summary is not a frame.
        /// </summary>
        /// <param name="senderSteamId">The authenticated transport sender.</param>
        /// <param name="senderNonce">The sender's proven current transport nonce.</param>
        /// <param name="sessionEpoch">The receiver's current session epoch.</param>
        /// <param name="worldGeneration">The receiver's current world generation.</param>
        /// <param name="localSteamId">This machine's own identity. The summary is addressed to it, so a summary
        /// from this machine, or a receiver with no identity, is refused.</param>
        /// <param name="data">The buffer holding the summary's bytes.</param>
        /// <param name="offset">Where the summary starts in <paramref name="data"/>.</param>
        /// <param name="count">The summary's byte count.</param>
        /// <param name="now">The receiver's clock, in seconds.</param>
        /// <param name="sessionMembers">The session members besides the sender, as for <see cref="Accept"/>.</param>
        public PresentationSummaryOutcome AcceptSummary(
            ulong senderSteamId,
            ulong senderNonce,
            ulong sessionEpoch,
            ulong worldGeneration,
            ulong localSteamId,
            byte[] data,
            int offset,
            int count,
            float now,
            ulong[] sessionMembers)
        {
            PresentationSummaryOutcome outcome = AcceptSummaryFrame(
                senderSteamId, senderNonce, sessionEpoch, worldGeneration, localSteamId,
                data, offset, count, now, sessionMembers);
            Bump(ref summaryOutcomes[(int)outcome]);
            return outcome;
        }

        private PresentationSummaryOutcome AcceptSummaryFrame(
            ulong senderSteamId,
            ulong senderNonce,
            ulong sessionEpoch,
            ulong worldGeneration,
            ulong localSteamId,
            byte[] data,
            int offset,
            int count,
            float now,
            ulong[] sessionMembers)
        {
            // The target is this machine. A summary from it, or a receiver with no
            // identity of its own, is not one this machine restores.
            if (senderSteamId == 0UL || senderNonce == 0UL || sessionEpoch == 0UL ||
                localSteamId == 0UL || senderSteamId == localSteamId)
            {
                return PresentationSummaryOutcome.Refused;
            }

            var commands = new PresentationCommand[PresentationCheckpointLimits.MaximumSummaryCommands];
            ulong owner;
            int commandCount;
            if (!PresentationSummaryCodec.TryDecode(data, offset, count, commands, out owner, out commandCount))
                return PresentationSummaryOutcome.Malformed;

            // Only the owner may send its summary: the envelope must name the
            // authenticated sender. A summary relayed by another peer names its
            // owner, and is refused here before anything else is read.
            if (owner != senderSteamId)
                return PresentationSummaryOutcome.NotOwner;

            PresentationCommandHeader first = commands[0].Header;
            for (int index = 0; index < commandCount; index++)
            {
                PresentationCommandHeader header = commands[index].Header;
                if (header.SessionEpoch != sessionEpoch)
                    return PresentationSummaryOutcome.WrongEpoch;
                if (header.PresentationId != first.PresentationId)
                    return PresentationSummaryOutcome.Malformed;
                if (TryFindOutsideMember(commands[index], senderSteamId, sessionMembers, out ulong _))
                    return PresentationSummaryOutcome.NotMember;
            }

            int place = IndexOf(senderSteamId);
            bool fresh = place < 0;
            if (fresh)
            {
                place = IndexOf(0UL);
                if (place < 0)
                    return PresentationSummaryOutcome.Refused;
            }

            Entry entry = fresh ? null : entries[place];
            if (entry != null && entry.Checkpoint != null)
                return PresentationSummaryOutcome.Busy;

            // The replay mark of this sender's incarnation decides, as it does for
            // an opening: a presentation at or below the mark already ran.
            bool sameIncarnation = entry != null && entry.SenderNonce == senderNonce;
            if (sameIncarnation && entry.ClosedEpoch == sessionEpoch &&
                first.PresentationId <= entry.ClosedPresentationId)
            {
                return PresentationSummaryOutcome.Replayed;
            }

            if (entry != null && !Take(ref entry.FrameWindowStartedAt, ref entry.FramesInWindow, now,
                    FrameWindowSeconds, MaximumFramesPerSecond))
            {
                return PresentationSummaryOutcome.Limited;
            }

            PresentationCheckpointState state;
            if (!PresentationCheckpointState.TryCreate(
                    sessionEpoch, senderSteamId, first.PresentationId, true, out state) ||
                !state.TryRestore(senderSteamId, commands, commandCount))
            {
                return PresentationSummaryOutcome.Refused;
            }

            if (fresh)
            {
                owners[place] = senderSteamId;
                entries[place] = new Entry();
                entry = entries[place];
            }

            if (entry.SenderNonce != senderNonce)
            {
                entry.SenderNonce = senderNonce;
                entry.ClosedPresentationId = 0U;
                entry.ClosedEpoch = 0UL;
            }

            entry.Checkpoint = state;
            entry.Cleanup = new PresentationCleanupLedger();
            entry.WorldGeneration = worldGeneration;
            entry.ScriptName = commands[0].Name;
            entry.OpenedAt = now;
            entry.Applied = commandCount;
            entry.Native = applier == null
                ? null
                : applier.Begin(sessionEpoch, first.PresentationId, entry.ScriptName);

            // Each restored command owes what a live frame of it would owe, under
            // the same policy: nothing is owed while the catalog switch is off.
            string script = entry.ScriptName;
            for (int at = 0; at < commandCount; at++)
            {
                PresentationCommand command = commands[at];
                if (PresentationApplierPolicy.Decide(
                        senderSteamId, senderSteamId, true, true, command,
                        catalogSwitchOn(script), false, null).Permitted)
                {
                    Record(entry.Cleanup, command);
                }
            }

            return PresentationSummaryOutcome.Restored;
        }

        /// <summary>
        /// The cleanup ledger of a sender's open presentation: what it has
        /// recorded and what is still owed. False when the sender has no open
        /// presentation, or once its presentation was let go.
        /// </summary>
        public bool TryGetCleanup(
            ulong ownerSteamId,
            out PresentationCleanupObligation accrued,
            out PresentationCleanupObligation outstanding)
        {
            accrued = PresentationCleanupObligation.None;
            outstanding = PresentationCleanupObligation.None;
            Entry entry = EntryOf(ownerSteamId);
            if (entry == null || entry.Checkpoint == null || entry.Cleanup == null)
                return false;

            accrued = entry.Cleanup.Accrued;
            outstanding = entry.Cleanup.Outstanding;
            return true;
        }

        /// <summary>
        /// Finds the first session member the command names that is not a
        /// current member of the session: not the authenticated sender and not
        /// listed in <paramref name="sessionMembers"/>. A command names a
        /// member by its member part, which ten kinds carry, or by the roster
        /// of the formation; both are read through the model's accessors,
        /// which hold zero and nothing for every kind that does not carry the
        /// part, so no kind can name a member this does not see. Zero names no
        /// one and is never a member. True with the member in
        /// <paramref name="outsideMember"/> when one is found; false when the
        /// command names no one outside the session or names no one at all.
        /// The same test must stand in front of any other path that takes a
        /// command into a checkpoint, such as the restore of a relayed
        /// summary.
        /// </summary>
        internal static bool TryFindOutsideMember(
            PresentationCommand command,
            ulong senderSteamId,
            ulong[] sessionMembers,
            out ulong outsideMember)
        {
            outsideMember = 0UL;
            if (command == null)
                return false;

            ulong named = command.MemberId;
            if (named != 0UL && !IsSessionMember(named, senderSteamId, sessionMembers))
            {
                outsideMember = named;
                return true;
            }

            int rosterCount = command.RosterCount;
            for (int index = 0; index < rosterCount; index++)
            {
                named = command.GetRosterMember(index);
                if (!IsSessionMember(named, senderSteamId, sessionMembers))
                {
                    outsideMember = named;
                    return true;
                }
            }

            return false;
        }

        private static bool IsSessionMember(
            ulong memberSteamId,
            ulong senderSteamId,
            ulong[] sessionMembers)
        {
            if (memberSteamId == 0UL)
                return false;
            if (memberSteamId == senderSteamId)
                return true;
            if (sessionMembers == null)
                return false;

            for (int index = 0; index < sessionMembers.Length; index++)
            {
                if (sessionMembers[index] == memberSteamId)
                    return true;
            }

            return false;
        }

        private PresentationShadowOutcome Open(
            int index,
            ulong senderSteamId,
            PresentationCommand opening,
            ulong worldGeneration,
            float now,
            ref PresentationShadowSummary released)
        {
            Entry entry = entries[index];
            PresentationCommandHeader header = opening.Header;

            // Presentation ids are monotonic within an incarnation and epoch.
            // A lower opening cannot supersede the sender's higher open id;
            // release it only after accepting a strictly newer opening.
            if (entry.Checkpoint != null &&
                entry.Checkpoint.SessionEpoch == header.SessionEpoch &&
                header.PresentationId <= entry.Checkpoint.PresentationId)
            {
                return PresentationShadowOutcome.Refused;
            }

            // An opening that is not above the highest id this sender let go
            // in this epoch is a replay of a closed presentation. Neither
            // opening it again nor letting the presentation the sender has
            // open go for it is safe once a gameplay applier is connected.
            if (entry.ClosedEpoch == header.SessionEpoch &&
                header.PresentationId <= entry.ClosedPresentationId)
            {
                return PresentationShadowOutcome.Refused;
            }

            PresentationCheckpointState state;
            if (!PresentationCheckpointState.TryCreate(
                    header.SessionEpoch, senderSteamId, header.PresentationId, true, out state))
            {
                return PresentationShadowOutcome.Refused;
            }

            // A presentation opens with sequence one; an opening that is not
            // its presentation's first command opens nothing.
            PresentationApply answer = state.Apply(senderSteamId, opening);
            if (answer != PresentationApply.Applied)
                return answer == PresentationApply.Gap
                    ? PresentationShadowOutcome.Gap
                    : PresentationShadowOutcome.Refused;

            // The superseded record is let go before the successor takes the
            // place, so its discharge can only reach its own ledger.
            if (entry.Checkpoint != null)
                released = Let(index, PresentationShadowRelease.Superseded, 0, PresentationEndCause.Superseded, now);

            entry.Checkpoint = state;
            entry.Cleanup = new PresentationCleanupLedger();
            entry.WorldGeneration = worldGeneration;
            entry.ScriptName = opening.Name;
            entry.OpenedAt = now;
            entry.Applied = 1;
            entry.Native = applier == null
                ? null
                : applier.Begin(header.SessionEpoch, header.PresentationId, entry.ScriptName);
            return PresentationShadowOutcome.Opened;
        }

        /// <summary>
        /// Give one frame its verdict from the applier policy. The facts are
        /// those the frame saw: the record it names as it stood before the
        /// frame, or the one it opened. The verdict is counted once in the
        /// receiver's totals, and beside its presentation: in the open record's
        /// counts, or, for the frame that ends it, in the summary it releases.
        /// </summary>
        private void Judge(
            ulong senderSteamId,
            ulong worldGeneration,
            PresentationCheckpointState priorRecord,
            ulong priorWorld,
            string priorScript,
            PresentationShadowOutcome outcome,
            PresentationCommand command,
            ref PresentationShadowSummary released)
        {
            if (command == null)
            {
                Bump(ref verdicts[(int)PresentationApplierReason.NoCommand]);
                return;
            }

            PresentationCommandHeader header = command.Header;
            bool opened = outcome == PresentationShadowOutcome.Opened;
            bool current = opened ||
                (priorRecord != null && priorRecord.PresentationId == header.PresentationId &&
                 priorRecord.SessionEpoch == header.SessionEpoch && priorWorld == worldGeneration);
            bool took = opened ||
                outcome == PresentationShadowOutcome.Applied ||
                outcome == PresentationShadowOutcome.Closed;
            string script = opened ? command.Name : priorScript;

            // No participant roster is held here, so the participant facts are
            // false and empty: the policy withholds the participant kinds and
            // any member a command names until an applier supplies them.
            PresentationApplierVerdict verdict = PresentationApplierPolicy.Decide(
                senderSteamId,
                current ? senderSteamId : 0UL,
                current,
                took,
                command,
                catalogSwitchOn(script),
                false,
                null);
            Bump(ref verdicts[(int)verdict.Reason]);

            Entry entry = EntryOf(senderSteamId);
            if (entry != null && entry.Checkpoint != null && entry.Checkpoint.PresentationId == header.PresentationId)
            {
                if (verdict.Permitted)
                {
                    Bump(ref entry.Permitted);

                    // Only a command the checkpoint took is recorded, and only
                    // one the policy would apply: a withheld frame owes nothing.
                    // The applier is asked after the restore is recorded, so what
                    // it writes is always owed, and for the sender's own record
                    // only: the state it is handed is the one made with that record.
                    if (took && entry.Cleanup != null)
                    {
                        Record(entry.Cleanup, command);
                        if (applier != null && entry.Native != null)
                            applier.Apply(senderSteamId, entry.Native, command);
                    }
                }
                else
                {
                    Bump(ref entry.Withheld);
                }
            }
            else if (!released.IsEmpty && released.OwnerSteamId == senderSteamId &&
                     released.PresentationId == header.PresentationId)
            {
                released = released.WithVerdict(verdict.Permitted);
            }
        }

        /// <summary>
        /// Let the open presentation of a place go. This is the one place a
        /// record is let go, so its cleanup ledger is discharged here, once:
        /// the ledger refuses a second end, and the record drops its ledger
        /// with its checkpoint.
        /// </summary>
        private PresentationShadowSummary Let(
            int index,
            PresentationShadowRelease release,
            ushort endCauseCode,
            PresentationEndCause cleanupCause,
            float now)
        {
            Entry entry = entries[index];
            PresentationCheckpointState open = entry.Checkpoint;

            // Remember the highest id let go in its epoch. A presentation of
            // another epoch does not raise this epoch's mark, and an epoch the
            // place has not seen yet starts a new one.
            if (entry.ClosedEpoch != open.SessionEpoch)
            {
                entry.ClosedEpoch = open.SessionEpoch;
                entry.ClosedPresentationId = open.PresentationId;
            }
            else if (entry.ClosedPresentationId < open.PresentationId)
            {
                entry.ClosedPresentationId = open.PresentationId;
            }

            // The restores are counted before the discharge and the ledger is
            // read only here: it keeps its record of what was accrued.
            int recorded = 0;
            int discharged = 0;
            PresentationCleanupLedger ledger = entry.Cleanup;
            if (ledger != null)
            {
                recorded = CountObligations(ledger.Accrued);
                discharged = DischargeCleanup(ledger, cleanupCause, applier, entry.Native);
            }

            float seconds = now - entry.OpenedAt;
            var summary = new PresentationShadowSummary(
                owners[index],
                open.PresentationId,
                entry.ScriptName,
                release,
                endCauseCode != 0 ? endCauseCode : open.EndCauseCode,
                open.SequenceFloor,
                seconds >= 0f && seconds <= float.MaxValue ? seconds : 0f,
                entry.Applied,
                entry.Duplicates,
                entry.Behind,
                entry.Gaps,
                entry.Refused,
                entry.Dropped,
                entry.Permitted,
                entry.Withheld,
                recorded,
                discharged);

            entry.Checkpoint = null;
            entry.Cleanup = null;
            entry.Native = null;
            entry.WorldGeneration = 0UL;
            entry.ScriptName = null;
            entry.OpenedAt = 0f;
            entry.Applied = 0;
            entry.Duplicates = 0;
            entry.Behind = 0;
            entry.Gaps = 0;
            entry.Refused = 0;
            entry.Dropped = 0;
            entry.Permitted = 0;
            entry.Withheld = 0;
            return summary;
        }

        /// <summary>
        /// Begin the end of a ledger with its cause, then run each restore the
        /// ledger owes: every filter layer is taken off, the native applier
        /// takes off what it put on the screen, then the restores are marked
        /// discharged. The ledger answers the first end only, so a second call
        /// does nothing, and the applier is asked only after the first end,
        /// once. The applier never throws, and a fault of it is swallowed all
        /// the same: the ledger settles whatever the screen did. Returns the
        /// number of restores discharged.
        /// </summary>
        internal static int DischargeCleanup(
            PresentationCleanupLedger ledger,
            PresentationEndCause cause,
            PresentationNativeApplier nativeApplier = null,
            PresentationNativeApplied nativeApplied = null)
        {
            PresentationCleanupObligation owed;
            if (!ledger.TryBeginEnd(cause, out owed))
                return 0;

            for (int filter = 1; filter <= PresentationCheckpointLimits.MaximumFilters; filter++)
            {
                while (ledger.TryReleaseFilterLayer((PresentationFilterKind)filter))
                {
                }
            }

            if (nativeApplier != null && nativeApplied != null)
            {
                try
                {
                    nativeApplier.Restore(nativeApplied);
                }
                catch (Exception)
                {
                }
            }

            return ledger.MarkDischarged(owed) ? CountObligations(owed) : 0;
        }

        /// <summary>
        /// The cause a record's end takes for its ledger. An end code that
        /// names no cause still owes the whole cleanup, under Failed.
        /// </summary>
        internal static PresentationEndCause CleanupCauseOf(ushort endCauseCode)
        {
            PresentationEndCause cause = PresentationEndCauses.FromCode(endCauseCode);
            return cause == PresentationEndCause.None ? PresentationEndCause.Failed : cause;
        }

        /// <summary>Record one permitted command the checkpoint took, in its ledger.</summary>
        private static void Record(PresentationCleanupLedger ledger, PresentationCommand command)
        {
            // A filter's debt is its layers: an "on" adds one and an "off"
            // takes one off, and the ledger refuses an "off" it owes nothing for.
            if (command.Kind == PresentationCommandKind.FilterSet)
            {
                if (command.Flag)
                    ledger.TryAddFilterLayer(command.FilterKind);
                else
                    ledger.TryReleaseFilterLayer(command.FilterKind);
                return;
            }

            ledger.AccrueFor(command.Kind);
        }

        /// <summary>The number of restores (obligation kinds) in a set.</summary>
        internal static int CountObligations(PresentationCleanupObligation obligations)
        {
            uint bits = (uint)obligations;
            int count = 0;
            while (bits != 0U)
            {
                count += (int)(bits & 1U);
                bits >>= 1;
            }

            return count;
        }

        private PresentationCheckpointState OpenOf(ulong ownerSteamId)
        {
            int index = ownerSteamId == 0UL ? -1 : IndexOf(ownerSteamId);
            return index < 0 || entries[index] == null ? null : entries[index].Checkpoint;
        }

        private Entry EntryOf(ulong ownerSteamId)
        {
            int index = ownerSteamId == 0UL ? -1 : IndexOf(ownerSteamId);
            return index < 0 ? null : entries[index];
        }

        private int IndexOf(ulong ownerSteamId)
        {
            for (int index = 0; index < MaximumOwners; index++)
            {
                if (owners[index] == ownerSteamId)
                    return index;
            }

            return -1;
        }

        /// <summary>
        /// Count one event against a window of <paramref name="length"/>
        /// seconds that starts at its first event. False, counting nothing,
        /// when the window is full or the time is not a number: a broken clock
        /// admits nothing rather than everything.
        /// </summary>
        internal static bool Take(
            ref float startedAt,
            ref int count,
            float now,
            float length,
            int maximum)
        {
            if (float.IsNaN(now) || float.IsInfinity(now))
                return false;

            if (count == 0 || now < startedAt || now - startedAt >= length)
            {
                startedAt = now;
                count = 0;
            }

            if (count >= maximum)
                return false;

            count++;
            return true;
        }

        internal static void Bump(ref int counter)
        {
            if (counter < int.MaxValue)
                counter++;
        }
    }

    /// <summary>
    /// The receiver as a peer-release store on
    /// <see cref="PeerSessionReleaseHub"/>. The hub releases a departed sender
    /// with <c>ReleasePeer</c>, and every open presentation at a session
    /// boundary with <c>ReleaseAll</c>; each release discharges the cleanup of
    /// the presentation it lets go, under the cause the reason names, and hands
    /// the summary to <c>released</c> once, for the transport to log.
    /// <para>
    /// The receiver keys its records by the authenticated Steam ID and holds no
    /// admission key, so <c>ReleaseStale</c> takes nothing here. A departure
    /// is released by its Steam ID.
    /// </para>
    /// </summary>
    public sealed class PresentationShadowPeerRecords : IPeerSessionRecords
    {
        private readonly PresentationShadowReceiver receiver;
        private readonly Func<float> clock;
        private readonly Action<PresentationShadowSummary> released;

        public PresentationShadowPeerRecords(
            PresentationShadowReceiver receiver,
            Func<float> clock,
            Action<PresentationShadowSummary> released)
        {
            this.receiver = receiver ?? throw new ArgumentNullException(nameof(receiver));
            this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
            this.released = released ?? throw new ArgumentNullException(nameof(released));
        }

        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (steamId == 0UL)
                return 0;

            PresentationShadowSummary summary;
            receiver.Forget(
                steamId, clock(), out summary, PresentationEndCauses.FromReleaseReason(reason));
            return Deliver(summary);
        }

        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            var buffer = new PresentationShadowSummary[PresentationShadowReceiver.MaximumOwners];
            int written = receiver.ClearCaused(
                PresentationEndCauses.FromReleaseReason(reason), clock(), buffer);
            for (int index = 0; index < written; index++)
                Deliver(buffer[index]);
            return written;
        }

        public int ReleaseStale(
            Func<PeerSessionKey, bool> isCurrent,
            PeerRecordReleaseReason reason)
        {
            if (isCurrent == null)
                throw new ArgumentNullException(nameof(isCurrent));
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            return 0;
        }

        private int Deliver(PresentationShadowSummary summary)
        {
            if (summary.IsEmpty)
                return 0;

            released(summary);
            return 1;
        }
    }

    /// <summary>The wording the two shadow summaries share.</summary>
    internal static class PresentationShadowText
    {
        /// <summary>
        /// A string as a log may show it: printable ASCII as it is and every
        /// other UTF-16 unit as <c>\uXXXX</c>, so a line break, a separator or
        /// a direction override in a peer's string cannot start a line or
        /// reorder one. Null is empty.
        /// </summary>
        public static string Printable(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";

            bool plain = true;
            for (int index = 0; index < value.Length; index++)
            {
                if (value[index] < ' ' || value[index] > '~')
                {
                    plain = false;
                    break;
                }
            }

            if (plain)
                return value;

            var text = new System.Text.StringBuilder(value.Length + 16);
            for (int index = 0; index < value.Length; index++)
            {
                char unit = value[index];
                if (unit >= ' ' && unit <= '~')
                    text.Append(unit);
                else
                    text.Append("\\u").Append(((int)unit).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
            }

            return text.ToString();
        }

        public static string DescribeRelease(PresentationShadowRelease release, ushort endCauseCode)
        {
            switch (release)
            {
                case PresentationShadowRelease.Ended:
                    return "ended " + DescribeEnd(endCauseCode);
                case PresentationShadowRelease.Superseded:
                    return "superseded by its owner's next presentation";
                case PresentationShadowRelease.WorldChanged:
                    return "dropped when its world changed";
                case PresentationShadowRelease.EpochChanged:
                    return "dropped when its session epoch changed";
                case PresentationShadowRelease.OwnerLeft:
                    return "dropped when its owner left";
                case PresentationShadowRelease.Cleared:
                    return "dropped at a session boundary";
                case PresentationShadowRelease.IncarnationChanged:
                    return "dropped when its sender restarted";
                default:
                    return "let go";
            }
        }

        public static string DescribeEnd(ushort endCauseCode)
        {
            PresentationEndCause cause = PresentationEndCauses.FromCode(endCauseCode);
            return cause == PresentationEndCause.None
                ? "with unknown cause code " + endCauseCode
                : cause.ToString();
        }

        public static string Seconds(float seconds)
        {
            return seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s";
        }
    }
}
