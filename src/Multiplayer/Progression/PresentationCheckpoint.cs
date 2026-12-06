using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What a checkpoint did with one offered command. Every answer other than
    /// <see cref="Applied"/> leaves the checkpoint exactly as it was, so a caller
    /// may perform the command's local effect only on <see cref="Applied"/>.
    /// </summary>
    public enum PresentationApply : byte
    {
        /// <summary>
        /// Refused and nothing changed: no command, a command before the
        /// presentation was opened, a second opening, a new member for a set
        /// that is full, or one more layer than a filter holds.
        /// </summary>
        None = 0,

        /// <summary>The command was reduced and the sequence floor moved to it.</summary>
        Applied = 1,

        /// <summary>Its sequence is the floor: the command was already taken.</summary>
        Duplicate = 2,

        /// <summary>Its sequence is below the floor: something later was already taken.</summary>
        Stale = 3,

        /// <summary>
        /// It was not sent by this presentation's owner, or names another session
        /// epoch or another presentation.
        /// </summary>
        WrongSession = 4,

        /// <summary>
        /// A contiguous checkpoint was offered a sequence that is not the next
        /// one. Applying it would hide whatever the missing commands left behind.
        /// </summary>
        Gap = 5,

        /// <summary>The presentation has ended; nothing may follow its end.</summary>
        Ended = 6
    }

    /// <summary>
    /// The fixed sizes of a checkpoint. A set never grows past its size, however
    /// many members a peer names, so a checkpoint is bounded by construction and
    /// a summary fits a buffer whose size is known before the state is.
    /// </summary>
    public static class PresentationCheckpointLimits
    {
        /// <summary>The listed filters; each holds its own layers.</summary>
        public const int MaximumFilters = 3;

        /// <summary>
        /// The layers one filter holds. The game adds a component for every
        /// "on" and takes one off for every "off", so a filter is a count of
        /// layers, not a flag. A story graph has at most six "on" nodes of one
        /// filter, none in a loop, and no more than two can be on together even
        /// if the waits between them are ignored; eight is that six with room
        /// to spare. A further "on" is refused, never folded into the layer
        /// before it.
        /// </summary>
        public const int MaximumFilterLayers = 8;

        /// <summary>The layers of every filter together: the size of the filter list.</summary>
        public const int MaximumFilterEntries = MaximumFilters * MaximumFilterLayers;

        public const int MaximumMusicOverrides = 8;

        public const int MaximumLoopingSounds = 16;

        /// <summary>
        /// The size of the carry set and of the final-pose set, each: one
        /// entry per target, a world object or a member.
        /// </summary>
        public const int MaximumActorEntries = 16;

        /// <summary>The paused playlists, by exact playlist name.</summary>
        public const int MaximumPlaylists = 4;

        /// <summary>The sound groups held at a volume, by exact group name.</summary>
        public const int MaximumGroupVolumes = 8;

        /// <summary>The animator parameters held, by target and exact parameter name.</summary>
        public const int MaximumActorAnimatorParams = 16;

        /// <summary>
        /// One command for each of the nineteen single-value slots and one for
        /// each member of each full set, each layer of each filter included.
        /// No state needs more, so a buffer of this size always fits a summary.
        /// </summary>
        public const int MaximumSummaryCommands =
            19 + MaximumFilterEntries + MaximumLoopingSounds + MaximumMusicOverrides +
            MaximumActorEntries + MaximumActorEntries + MaximumPlaylists +
            MaximumGroupVolumes + MaximumActorAnimatorParams;
    }

    /// <summary>
    /// What one presentation has left on screen and in the speakers so far: the
    /// reduction of its commands to one value per slot and one bounded set per
    /// set slot.
    ///
    /// It exists for the peer that starts watching late. Replaying every command
    /// would make that peer sit through transitions that finished long ago and
    /// hear every one-shot again; sending nothing leaves it without the
    /// letterbox, the fade or the music everyone else has. The checkpoint keeps
    /// only what still matters and can emit it as a short list of commands.
    ///
    /// One instance is one presentation, named by the session epoch, the Steam id
    /// of its owner and the presentation id. The owner is the authenticated
    /// transport sender, never a value read from a frame, and a command from
    /// anyone else is answered <see cref="PresentationApply.WrongSession"/>
    /// before anything is looked at, so one player cannot write another player's
    /// presentation.
    ///
    /// The checkpoint reduces every command of its presentation, whoever the
    /// command is for. Whether this machine performs the effect is the decision
    /// of whoever applies it, by the audience of the kind; the checkpoint has to
    /// see all of them or its sequence numbers would have holes.
    ///
    /// It models state, not behaviour: it says a fade is opaque, not what an
    /// instant fade looks like on a machine that joins late.
    /// </summary>
    public sealed class PresentationCheckpointState
    {
        /// <summary>What reducing one command did, for the two callers that need to know.</summary>
        private enum Change : byte
        {
            /// <summary>Not reduced and nothing changed.</summary>
            Refused = 0,
            /// <summary>Reduced; no slot gained a value and no set gained a member.</summary>
            Kept = 1,
            /// <summary>
            /// A slot now holds this command, or a set gained it as a new member
            /// or a filter as one more layer.
            /// </summary>
            Wrote = 2
        }

        /// <summary>What a set does with a member that is named again.</summary>
        private enum Naming : byte
        {
            /// <summary>It replaces the member in its place.</summary>
            Replace = 0,

            /// <summary>It moves the member to the end: the game's override music list.</summary>
            MoveToEnd = 1,

            /// <summary>
            /// It adds another member at the end, up to a limit for each key,
            /// and a removal takes the oldest of that key: the game's filter
            /// components, one more for every "on" and the first found taken
            /// off for every "off".
            /// </summary>
            AddAnother = 2
        }

        /// <summary>
        /// An ordered set with a fixed size. In a plain set the order is the
        /// order of first arrival, and replacing a member keeps its place. A
        /// stack instead moves a member named again to the end, as the game's
        /// override music list does, so its last member is the one on top. The
        /// filters are layered: a member named again is a layer on top of the
        /// others, never a replacement, and the order is the order the layers
        /// were added in, which is the order of the components the game keeps.
        /// In every form two checkpoints that hold the same members list them
        /// the same way.
        /// </summary>
        private sealed class MemberSet
        {
            private readonly PresentationSlot slot;
            private readonly Naming naming;
            private readonly int layersPerKey;
            private readonly PresentationCommand[] members;
            private int count;

            public MemberSet(PresentationSlot slot, int capacity, Naming naming, int layersPerKey)
            {
                this.slot = slot;
                this.naming = naming;
                this.layersPerKey = layersPerKey;
                members = new PresentationCommand[capacity];
            }

            public int Count { get { return count; } }

            public PresentationCommand At(int index)
            {
                return index >= 0 && index < count ? members[index] : null;
            }

            public Change Put(PresentationCommand command)
            {
                if (naming == Naming.AddAnother)
                {
                    // One more layer, never a replacement. At its limit, or with
                    // the list full, it is refused: nothing grows, moves or is
                    // folded into the layer before it.
                    if (count == members.Length || CountOf(command) >= layersPerKey)
                        return Change.Refused;

                    members[count++] = command;
                    return Change.Wrote;
                }

                int index = IndexOf(command);
                if (index >= 0)
                {
                    // Not a new member either way, so a full set takes it.
                    if (naming == Naming.MoveToEnd)
                    {
                        for (int next = index + 1; next < count; next++)
                            members[next - 1] = members[next];
                        index = count - 1;
                    }

                    members[index] = command;
                    return Change.Kept;
                }

                // Full: refused, never grown. The size is the bound a peer
                // cannot talk its way past.
                if (count == members.Length)
                    return Change.Refused;

                members[count++] = command;
                return Change.Wrote;
            }

            /// <summary>
            /// Removes the first member with this key: the only one in a plain
            /// set or a stack, the oldest layer in a layered one. A key that is
            /// not there changes nothing.
            /// </summary>
            public void Remove(PresentationCommand key)
            {
                int index = IndexOf(key);
                if (index < 0)
                    return;

                for (int next = index + 1; next < count; next++)
                    members[next - 1] = members[next];
                members[--count] = null;
            }

            public void Clear()
            {
                for (int index = 0; index < count; index++)
                    members[index] = null;
                count = 0;
            }

            public void CopyFrom(MemberSet other)
            {
                Clear();
                for (int index = 0; index < other.count; index++)
                    members[index] = other.members[index];
                count = other.count;
            }

            private int IndexOf(PresentationCommand key)
            {
                for (int index = 0; index < count; index++)
                {
                    if (SameMember(slot, members[index], key))
                        return index;
                }

                return -1;
            }

            private int CountOf(PresentationCommand key)
            {
                int found = 0;
                for (int index = 0; index < count; index++)
                {
                    if (SameMember(slot, members[index], key))
                        found++;
                }

                return found;
            }
        }

        // Slots are numbered from one; index zero is the slot nothing writes,
        // and so is index four, the retired cinematics slot.
        private const int SlotCount = (int)PresentationSlot.ActorAnimatorParams + 1;

        private readonly ulong sessionEpoch;
        private readonly ulong ownerSteamId;
        private readonly uint presentationId;
        private readonly bool contiguous;

        // The command that last gave each single-value slot a value, or null
        // where the slot is at its default. A command is immutable and was
        // validated when it was built, so keeping it is keeping the value.
        private readonly PresentationCommand[] slots =
            new PresentationCommand[SlotCount];

        // The filters are layers in the order they were added, up to a limit for
        // each filter; every other set holds one member per key.
        private readonly MemberSet filters = new MemberSet(
            PresentationSlot.Filters, PresentationCheckpointLimits.MaximumFilterEntries, Naming.AddAnother,
            PresentationCheckpointLimits.MaximumFilterLayers);
        private readonly MemberSet loopingSounds = new MemberSet(
            PresentationSlot.LoopingSounds, PresentationCheckpointLimits.MaximumLoopingSounds, Naming.Replace, 1);
        private readonly MemberSet musicOverrides = new MemberSet(
            PresentationSlot.MusicOverrides, PresentationCheckpointLimits.MaximumMusicOverrides, Naming.MoveToEnd, 1);
        private readonly MemberSet actorCarry = new MemberSet(
            PresentationSlot.ActorCarry, PresentationCheckpointLimits.MaximumActorEntries, Naming.Replace, 1);
        private readonly MemberSet actorFinalPose = new MemberSet(
            PresentationSlot.ActorFinalPose, PresentationCheckpointLimits.MaximumActorEntries, Naming.Replace, 1);
        private readonly MemberSet playlists = new MemberSet(
            PresentationSlot.Playlists, PresentationCheckpointLimits.MaximumPlaylists, Naming.Replace, 1);
        private readonly MemberSet groupVolumes = new MemberSet(
            PresentationSlot.GroupVolumes, PresentationCheckpointLimits.MaximumGroupVolumes, Naming.Replace, 1);
        private readonly MemberSet actorAnimatorParams = new MemberSet(
            PresentationSlot.ActorAnimatorParams, PresentationCheckpointLimits.MaximumActorAnimatorParams,
            Naming.Replace, 1);

        private uint sequenceFloor;
        private bool ended;
        private ushort endCauseCode;

        private PresentationCheckpointState(
            ulong sessionEpoch,
            ulong ownerSteamId,
            uint presentationId,
            bool contiguous)
        {
            this.sessionEpoch = sessionEpoch;
            this.ownerSteamId = ownerSteamId;
            this.presentationId = presentationId;
            this.contiguous = contiguous;
        }

        /// <summary>
        /// A checkpoint for one presentation. Zero is the unset value of all
        /// three identifiers, so a checkpoint that would match an unset header
        /// or an unknown sender cannot be made.
        ///
        /// A contiguous checkpoint takes only the next sequence and reports
        /// anything else above its floor as a gap. That is the form for an
        /// ordered, reliable channel, where a hole means a command was lost and
        /// the state can no longer be trusted. The other form takes any higher
        /// sequence.
        /// </summary>
        public static bool TryCreate(
            ulong sessionEpoch,
            ulong ownerSteamId,
            uint presentationId,
            bool contiguous,
            out PresentationCheckpointState state)
        {
            state = null;
            if (sessionEpoch == 0UL || ownerSteamId == 0UL || presentationId == 0U)
                return false;

            state = new PresentationCheckpointState(
                sessionEpoch, ownerSteamId, presentationId, contiguous);
            return true;
        }

        public ulong SessionEpoch { get { return sessionEpoch; } }
        public ulong OwnerSteamId { get { return ownerSteamId; } }
        public uint PresentationId { get { return presentationId; } }
        public bool IsContiguous { get { return contiguous; } }

        /// <summary>The sequence of the last command taken; zero before the first.</summary>
        public uint SequenceFloor { get { return sequenceFloor; } }

        public bool HasBegun
        {
            get { return slots[(int)PresentationSlot.Session] != null; }
        }

        public bool HasEnded { get { return ended; } }

        /// <summary>
        /// The code the ending command carried, zero while the presentation is
        /// open. Its list belongs to the cleanup ledger; an end is taken
        /// whatever the code says, because refusing an end would leave the
        /// presentation open here for ever.
        /// </summary>
        public ushort EndCauseCode { get { return endCauseCode; } }

        /// <summary>
        /// True when nothing but the opening remains: no slot holds a value and
        /// every set is empty.
        /// </summary>
        public bool IsAtDefault
        {
            get
            {
                for (int slot = (int)PresentationSlot.Session + 1; slot < SlotCount; slot++)
                {
                    if (slots[slot] != null)
                        return false;
                }

                return filters.Count == 0 && loopingSounds.Count == 0 &&
                       musicOverrides.Count == 0 && actorCarry.Count == 0 &&
                       actorFinalPose.Count == 0 && playlists.Count == 0 &&
                       groupVolumes.Count == 0 && actorAnimatorParams.Count == 0;
            }
        }

        /// <summary>
        /// The command that gave a single-value slot its value, or null when the
        /// slot is at its default, is a set, or is not a slot. Its duration and
        /// its sequence are those of the command that wrote it (zero and the
        /// floor after a restore); neither is part of the state.
        /// </summary>
        public PresentationCommand GetSlotCommand(PresentationSlot slot)
        {
            int index = (int)slot;
            return index > 0 && index < SlotCount ? slots[index] : null;
        }

        /// <summary>
        /// The number of members of a set slot, the layers of every filter
        /// together for the filters; zero for any other slot.
        /// </summary>
        public int GetMemberCount(PresentationSlot slot)
        {
            MemberSet set = SetOf(slot);
            return set == null ? 0 : set.Count;
        }

        /// <summary>
        /// One member of a set slot, or null: in order of first arrival, for
        /// the music overrides in stack order, the top one last, and for the
        /// filters one layer after another in the order they were added.
        /// </summary>
        public PresentationCommand GetMember(PresentationSlot slot, int index)
        {
            MemberSet set = SetOf(slot);
            return set == null ? null : set.At(index);
        }

        /// <summary>
        /// The layers one filter holds now: zero for a filter that is off and
        /// for a value that is not a listed filter.
        /// </summary>
        public int GetFilterLayers(PresentationFilterKind filter)
        {
            int layers = 0;
            for (int index = 0; index < filters.Count; index++)
            {
                if (filters.At(index).FilterKind == filter)
                    layers++;
            }

            return layers;
        }

        /// <summary>
        /// Reduce one command of this presentation.
        ///
        /// The questions are asked in a fixed order and each refusal changes
        /// nothing: who sent it and which presentation it names, where its
        /// sequence stands against the floor, whether the presentation is still
        /// open, whether a contiguous checkpoint is being offered a hole, and
        /// only then what the command says. The floor moves only for a command
        /// that was reduced, so a refused command can be offered again, and the
        /// owner, which reduces a command before it sends it, can reuse the
        /// sequence of one that was refused.
        /// </summary>
        /// <param name="senderSteamId">The authenticated transport sender.</param>
        public PresentationApply Apply(ulong senderSteamId, PresentationCommand command)
        {
            if (command == null)
                return PresentationApply.None;

            PresentationCommandHeader header = command.Header;
            if (senderSteamId != ownerSteamId ||
                header.SessionEpoch != sessionEpoch ||
                header.PresentationId != presentationId)
            {
                return PresentationApply.WrongSession;
            }

            if (header.Sequence == sequenceFloor)
                return PresentationApply.Duplicate;
            if (header.Sequence < sequenceFloor)
                return PresentationApply.Stale;
            if (ended)
                return PresentationApply.Ended;
            if (contiguous && header.Sequence - sequenceFloor != 1U)
                return PresentationApply.Gap;

            // A presentation is opened once and first: without the opening
            // there is no script to attribute anything to, and a second opening
            // under the same id would be a second presentation in disguise.
            if (HasBegun == (command.Kind == PresentationCommandKind.SessionBegin))
                return PresentationApply.None;

            if (Reduce(command) == Change.Refused)
                return PresentationApply.None;

            sequenceFloor = header.Sequence;
            return PresentationApply.Applied;
        }

        /// <summary>
        /// The number of commands <see cref="TrySummarize"/> would write now;
        /// zero when there is nothing to summarize.
        /// </summary>
        public int SummaryCommandCount
        {
            get
            {
                if (!HasBegun || ended)
                    return 0;

                int count = WriteSummary(
                    new PresentationCommand[PresentationCheckpointLimits.MaximumSummaryCommands]);
                return count < 0 ? 0 : count;
            }
        }

        /// <summary>
        /// Write the shortest list of commands that brings a late peer to this
        /// state: the opening, then one command for each slot that is away from
        /// its default and one for each set member, in slot order and, inside a
        /// set, in the set's order: first arrival, or stack order for the
        /// music overrides, so a late peer pushes them in the same order and
        /// ends with the same track on top. A filter is listed once for each
        /// of its layers, the layers of all filters in the order they were
        /// added, so a late peer stacks them as the others did. Nothing
        /// momentary is in it.
        ///
        /// Each kind's late-join rule decides its command: replayed as it was,
        /// replayed with a zero duration, or left out. A tutorial window is left
        /// out by that rule: each participant reads and closes its own, and a
        /// late peer is not shown a window that opened before it arrived, so
        /// its checkpoint holds that one slot at its default.
        ///
        /// Every command carries the sequence floor, so the peer that restores
        /// from the list continues with the command after it.
        ///
        /// False, with nothing written, when the presentation has not been
        /// opened or has ended (there is nothing to join), or when the buffer is
        /// missing or too small.
        /// </summary>
        public bool TrySummarize(PresentationCommand[] buffer, out int count)
        {
            count = 0;
            if (buffer == null || !HasBegun || ended)
                return false;

            // Built aside first: a buffer that turns out too small is left
            // untouched instead of half written.
            PresentationCommand[] scratch =
                new PresentationCommand[PresentationCheckpointLimits.MaximumSummaryCommands];
            int needed = WriteSummary(scratch);
            if (needed <= 0 || needed > buffer.Length)
                return false;

            Array.Copy(scratch, buffer, needed);
            count = needed;
            return true;
        }

        /// <summary>
        /// Take a summary into a checkpoint that has seen nothing yet.
        ///
        /// The whole list is checked on a copy before this checkpoint changes,
        /// so a refused summary leaves it unused and able to take a correct one.
        /// A list is refused unless it is what <see cref="TrySummarize"/> writes:
        /// from the owner, for this presentation, the opening first, one
        /// sequence throughout, only kinds that are replayed, no transition left
        /// on a kind that is replayed without one, each slot and each set member
        /// at most once, a filter once for each of its layers and no more than
        /// it holds, and nothing that merely restates a default.
        ///
        /// It takes only the owner's summary. Whether the host may relay one is
        /// undecided, and until it is decided a relayed summary is refused.
        /// </summary>
        /// <param name="senderSteamId">The authenticated transport sender.</param>
        public bool TryRestore(
            ulong senderSteamId,
            PresentationCommand[] summary,
            int count)
        {
            if (summary == null || count <= 0 || count > summary.Length ||
                count > PresentationCheckpointLimits.MaximumSummaryCommands)
            {
                return false;
            }

            if (senderSteamId != ownerSteamId || HasBegun || ended || sequenceFloor != 0U)
                return false;

            PresentationCheckpointState scratch = new PresentationCheckpointState(
                sessionEpoch, ownerSteamId, presentationId, contiguous);
            uint sequence = 0U;
            // One bit per single-value slot that the list has named. A ulong
            // holds slots 0 to 63; the slot list ends at 28, and a test pins
            // every slot below 64, because a larger shift would wrap round
            // and alias a lower slot without any error.
            ulong slotsSeen = 0UL;
            for (int index = 0; index < count; index++)
            {
                PresentationCommand command = summary[index];
                if (command == null)
                    return false;

                PresentationCommandHeader header = command.Header;
                if (header.SessionEpoch != sessionEpoch ||
                    header.PresentationId != presentationId)
                {
                    return false;
                }

                if (index == 0)
                {
                    if (command.Kind != PresentationCommandKind.SessionBegin)
                        return false;
                    sequence = header.Sequence;
                }
                else if (header.Sequence != sequence)
                {
                    return false;
                }

                PresentationLateJoinRule rule =
                    PresentationCommandPolicy.GetLateJoinRule(command.Kind);
                if (rule != PresentationLateJoinRule.Replay &&
                    rule != PresentationLateJoinRule.ReplayInstant)
                {
                    return false;
                }

                if (rule == PresentationLateJoinRule.ReplayInstant && command.Duration != 0f)
                    return false;

                if (PresentationCommandPolicy.GetPersistence(command.Kind) ==
                    PresentationPersistence.ReplaceSlot)
                {
                    ulong bit = 1UL << (int)PresentationCommandPolicy.GetSlot(command.Kind);
                    if ((slotsSeen & bit) != 0UL)
                        return false;
                    slotsSeen |= bit;
                }

                // A summary only ever adds: a command that restates a default,
                // repeats a member or does not fit is not one a summary holds.
                // A filter's repeat is another layer, which fits up to its limit.
                if (scratch.Reduce(command) != Change.Wrote)
                    return false;
            }

            for (int slot = 0; slot < SlotCount; slot++)
                slots[slot] = scratch.slots[slot];
            filters.CopyFrom(scratch.filters);
            loopingSounds.CopyFrom(scratch.loopingSounds);
            musicOverrides.CopyFrom(scratch.musicOverrides);
            actorCarry.CopyFrom(scratch.actorCarry);
            actorFinalPose.CopyFrom(scratch.actorFinalPose);
            playlists.CopyFrom(scratch.playlists);
            groupVolumes.CopyFrom(scratch.groupVolumes);
            actorAnimatorParams.CopyFrom(scratch.actorAnimatorParams);
            sequenceFloor = sequence;
            return true;
        }

        /// <summary>
        /// The reduction itself: one case per kind, and a kind without a case is
        /// refused. Which slot a kind writes is read from the policy table, not
        /// repeated here, and a kind whose table answer does not fit what the
        /// case does is refused as well, so the two cannot drift apart silently.
        /// A refusal changes nothing.
        /// </summary>
        private Change Reduce(PresentationCommand command)
        {
            switch (command.Kind)
            {
                // An empty ambient clip and any snapshot are values as well:
                // the ambient stopped, the mixer switched. Only a cleanup and
                // the end return those two slots to their default.
                case PresentationCommandKind.SessionBegin:
                case PresentationCommandKind.CameraFlyTo:
                case PresentationCommandKind.CameraCinematicFly:
                case PresentationCommandKind.SubtitleShow:
                case PresentationCommandKind.CornerTalk:
                case PresentationCommandKind.AmbientPlay:
                case PresentationCommandKind.AudioSnapshot:
                case PresentationCommandKind.FormationAssign:
                    return Write(command, true);

                case PresentationCommandKind.CameraFlyBack:
                case PresentationCommandKind.SubtitleHide:
                case PresentationCommandKind.CornerTalkHide:
                    return Write(command, false);

                // The flag is the non-default state of each of these: on,
                // visible, shown, hidden, low-pass.
                case PresentationCommandKind.Letterbox:
                case PresentationCommandKind.IllustrationShow:
                case PresentationCommandKind.PerspectiveText:
                case PresentationCommandKind.Tutorial:
                case PresentationCommandKind.HudVisibility:
                case PresentationCommandKind.AudioMixer:
                    return Write(command, command.Flag);

                // Only a fade that covers the screen leaves it covered.
                case PresentationCommandKind.Fade:
                    return Write(command, command.FadeMode == PresentationFadeMode.Cover);

                // Open on either background is held; closed is the default.
                case PresentationCommandKind.IllustrationPanel:
                    return Write(command, command.PanelState != PresentationPanelState.Closed);

                // The environment slots hold every form but the released one,
                // which returns the slot to the observer's own world state.
                case PresentationCommandKind.EnvironmentState:
                case PresentationCommandKind.EnvironmentPreset:
                case PresentationCommandKind.PseudoTime:
                case PresentationCommandKind.WeatherOverride:
                    return Write(command, !PresentationCommandPolicy.IsReleasedForm(
                        command.Kind, command.Mode, command.Flag));

                case PresentationCommandKind.FilterSet:
                case PresentationCommandKind.PlaylistPause:
                case PresentationCommandKind.ActorCarry:
                    return Member(command, command.Flag, true);

                // Off without a name is the stop-all form: it ends every
                // override this presentation pushed, and only those.
                case PresentationCommandKind.MusicOverride:
                    if (!command.Flag && command.Name.Length == 0)
                        return ClearMembers(command);
                    return Member(command, command.Flag, true);

                // A cue that plays once is heard and gone; only a looping one
                // is still sounding when a peer arrives late.
                case PresentationCommandKind.AudioCue:
                    return Member(command, true, command.Flag);

                case PresentationCommandKind.AudioStop:
                    return Member(command, false, true);

                case PresentationCommandKind.AudioGroupVolume:
                case PresentationCommandKind.ActorFinalPose:
                case PresentationCommandKind.ActorAnimatorParam:
                    return Member(command, true, true);

                case PresentationCommandKind.Cleanup:
                    ClearDurable();
                    return Change.Kept;

                case PresentationCommandKind.SessionEnd:
                    ClearDurable();
                    ended = true;
                    endCauseCode = command.Id;
                    return Change.Kept;

                // A timed cinematic ends by itself, so it keeps nothing either.
                case PresentationCommandKind.CameraCinematics:
                case PresentationCommandKind.CameraShake:
                case PresentationCommandKind.IntroPlay:
                case PresentationCommandKind.MusicPlay:
                case PresentationCommandKind.EffectOneShot:
                case PresentationCommandKind.EffectBubble:
                case PresentationCommandKind.ActorWalkTo:
                case PresentationCommandKind.ActorFacing:
                case PresentationCommandKind.ActorAnimation:
                    return Change.Kept;

                default:
                    return Change.Refused;
            }
        }

        private Change Write(PresentationCommand command, bool keep)
        {
            PresentationSlot slot = PresentationCommandPolicy.GetSlot(command.Kind);
            int index = (int)slot;
            if (index <= 0 || index >= SlotCount || SetOf(slot) != null)
                return Change.Refused;

            slots[index] = keep ? command : null;
            return keep ? Change.Wrote : Change.Kept;
        }

        /// <summary>
        /// Adds or removes one member. For a filter an addition is one more
        /// layer, refused at the filter's limit, and a removal takes its
        /// oldest layer off, or changes nothing when it has none: the game's
        /// "off" with nothing to destroy does nothing, so it leaves no debt
        /// for a later "on" to cancel.
        /// </summary>
        private Change Member(PresentationCommand command, bool add, bool durable)
        {
            MemberSet set = SetOf(PresentationCommandPolicy.GetSlot(command.Kind));
            if (set == null)
                return Change.Refused;
            if (!durable)
                return Change.Kept;
            if (add)
                return set.Put(command);

            set.Remove(command);
            return Change.Kept;
        }

        /// <summary>
        /// Empties the set the kind writes. It adds nothing, so a summary
        /// never holds it and a restore refuses it.
        /// </summary>
        private Change ClearMembers(PresentationCommand command)
        {
            MemberSet set = SetOf(PresentationCommandPolicy.GetSlot(command.Kind));
            if (set == null)
                return Change.Refused;

            set.Clear();
            return Change.Kept;
        }

        /// <summary>
        /// Everything but the opening returns to its default. The opening stays:
        /// a cleanup leaves the presentation open, and an ended one still says
        /// which script it was.
        /// </summary>
        private void ClearDurable()
        {
            for (int slot = (int)PresentationSlot.Session + 1; slot < SlotCount; slot++)
                slots[slot] = null;

            filters.Clear();
            loopingSounds.Clear();
            musicOverrides.Clear();
            actorCarry.Clear();
            actorFinalPose.Clear();
            playlists.Clear();
            groupVolumes.Clear();
            actorAnimatorParams.Clear();
        }

        private MemberSet SetOf(PresentationSlot slot)
        {
            switch (slot)
            {
                case PresentationSlot.Filters:
                    return filters;
                case PresentationSlot.LoopingSounds:
                    return loopingSounds;
                case PresentationSlot.MusicOverrides:
                    return musicOverrides;
                case PresentationSlot.ActorCarry:
                    return actorCarry;
                case PresentationSlot.ActorFinalPose:
                    return actorFinalPose;
                case PresentationSlot.Playlists:
                    return playlists;
                case PresentationSlot.GroupVolumes:
                    return groupVolumes;
                case PresentationSlot.ActorAnimatorParams:
                    return actorAnimatorParams;
                default:
                    return null;
            }
        }

        /// <summary>
        /// What makes two commands the same member: the filter, whose layers
        /// all share it; the sound, track, playlist or sound group name; the
        /// target; or, for an animator parameter, the target and the parameter
        /// name together. A slot that is not a set has no members, so nothing
        /// is the same member there.
        /// </summary>
        private static bool SameMember(
            PresentationSlot slot,
            PresentationCommand left,
            PresentationCommand right)
        {
            switch (slot)
            {
                case PresentationSlot.Filters:
                    return left.Mode == right.Mode;
                case PresentationSlot.LoopingSounds:
                case PresentationSlot.MusicOverrides:
                case PresentationSlot.Playlists:
                case PresentationSlot.GroupVolumes:
                    return string.Equals(left.Name, right.Name, StringComparison.Ordinal);
                case PresentationSlot.ActorCarry:
                case PresentationSlot.ActorFinalPose:
                    return SameTarget(left, right);
                case PresentationSlot.ActorAnimatorParams:
                    return SameTarget(left, right) &&
                           string.Equals(left.Name, right.Name, StringComparison.Ordinal);
                default:
                    return false;
            }
        }

        /// <summary>
        /// One target, by its form and its number: a world object by its
        /// unique id, or a session member by its member id. A command of these
        /// kinds names exactly one of the two and holds zero in the other, so
        /// comparing both compares the form and the number, and a unique id
        /// and a member id that hold the same number are two targets.
        /// </summary>
        private static bool SameTarget(PresentationCommand left, PresentationCommand right)
        {
            return left.MemberId == right.MemberId &&
                   left.ActorUniqueId == right.ActorUniqueId;
        }

        /// <summary>
        /// Writes the summary into <paramref name="target"/> and answers how
        /// many commands it wrote, or a negative number when one could not be
        /// written. Slots are visited by number so the order is the same on
        /// every machine.
        /// </summary>
        private int WriteSummary(PresentationCommand[] target)
        {
            int count = 0;
            for (int slot = (int)PresentationSlot.Session; slot < SlotCount; slot++)
            {
                MemberSet set = SetOf((PresentationSlot)slot);
                if (set == null)
                {
                    if (slots[slot] != null && !Emit(target, ref count, slots[slot]))
                        return -1;
                    continue;
                }

                for (int index = 0; index < set.Count; index++)
                {
                    if (!Emit(target, ref count, set.At(index)))
                        return -1;
                }
            }

            return count;
        }

        private bool Emit(
            PresentationCommand[] target,
            ref int count,
            PresentationCommand retained)
        {
            PresentationLateJoinRule rule =
                PresentationCommandPolicy.GetLateJoinRule(retained.Kind);
            if (rule == PresentationLateJoinRule.Skip)
                return true;

            // A kind the table does not answer for is not replayed by guess.
            if (rule != PresentationLateJoinRule.Replay &&
                rule != PresentationLateJoinRule.ReplayInstant)
            {
                return false;
            }

            PresentationCommand replay;
            if (count >= target.Length ||
                !retained.TryWithSequence(
                    sequenceFloor,
                    rule == PresentationLateJoinRule.ReplayInstant,
                    out replay))
            {
                return false;
            }

            target[count++] = replay;
            return true;
        }
    }
}
