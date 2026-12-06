using System;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What every presentation command is keyed by.
    ///
    /// <list type="bullet">
    /// <item><see cref="SessionEpoch"/> is the same session epoch the actor
    /// operation binding and the host command envelope carry, so a command from
    /// a session that has ended cannot be mistaken for one of the current
    /// session.</item>
    /// <item><see cref="PresentationId"/> names one presentation of its sender,
    /// so two presentations of one sender, or the same script started twice, are
    /// never told apart by script name and distance.</item>
    /// <item><see cref="Sequence"/> orders the commands of one presentation, so
    /// a duplicate, a late arrival and a gap are each recognisable.</item>
    /// </list>
    ///
    /// The sender is deliberately absent. It is the authenticated transport
    /// sender; a sender field in the body would be a claim a peer could forge.
    /// </summary>
    public readonly struct PresentationCommandHeader
    {
        public readonly ulong SessionEpoch;
        public readonly uint PresentationId;
        public readonly uint Sequence;
        public readonly PresentationCommandKind Kind;

        public PresentationCommandHeader(
            ulong sessionEpoch,
            uint presentationId,
            uint sequence,
            PresentationCommandKind kind)
        {
            SessionEpoch = sessionEpoch;
            PresentationId = presentationId;
            Sequence = sequence;
            Kind = kind;
        }

        /// <summary>
        /// Zero is the unset value of every identifier and of the kind, so the
        /// default header is invalid and an unset one can never address anything.
        /// </summary>
        public bool IsValid
        {
            get
            {
                return SessionEpoch != 0UL && PresentationId != 0U &&
                       Sequence != 0U && PresentationCommandPolicy.IsDefined(Kind);
            }
        }
    }

    /// <summary>
    /// One presentation command: a header and the body parts its kind names in
    /// <see cref="PresentationCommandPolicy.GetFields"/>.
    ///
    /// An instance can only be obtained from a factory, and every factory and
    /// the decoder end in the same check, <see cref="TryCreate"/>. So a command
    /// that exists is valid: its strings fit and are encodable, its floats are
    /// finite, its value lies in its kind's range, its required parts are
    /// present, the parts that only some forms of a kind need included, its
    /// target takes one of the forms its kind allows, a released form
    /// carries nothing else and every part its kind does not carry holds the
    /// default. A receiver therefore never applies a
    /// value that was not validated, and the encoder never meets a command it
    /// must refuse. It is immutable for the same reason: a command that was
    /// checked cannot become invalid afterwards.
    ///
    /// What a command does NOT establish: that its sender may run the
    /// presentation, that the named actor, member, sound or roster member
    /// exists or belongs to this session. Those are decisions for whoever
    /// takes it in or applies it. The shadow receiver refuses a member or
    /// roster member outside its session before a checkpoint takes the
    /// command; what a command that names a member may change is the
    /// applier's; see <see cref="PresentationCommandFields.Member"/>.
    /// </summary>
    public sealed class PresentationCommand
    {
        /// <summary>UTF-8 byte ceiling of a name, an object id and a custom tag.</summary>
        public const int MaximumIdBytes = 64;

        /// <summary>UTF-8 byte ceiling of displayed text.</summary>
        public const int MaximumTextBytes = 512;

        /// <summary>
        /// A transition longer than this is not a transition a cutscene uses; the
        /// ceiling keeps a peer from parking another machine in a day-long fade.
        /// </summary>
        public const float MaximumDurationSeconds = 120f;

        /// <summary>The largest party: a roster never names more members.</summary>
        public const int MaximumRosterMembers = 4;

        /// <summary>
        /// The largest whole number an animator integer parameter may carry:
        /// 2^24, up to which a float holds every integer exactly, so the game's
        /// <c>(int)value</c> reads back the number that was sent.
        /// </summary>
        public const float MaximumAnimatorInteger = 16777216f;

        // Strict on purpose: an unpaired surrogate has no UTF-8 form, and the
        // lenient encoding would silently send a replacement character instead.
        private static readonly UTF8Encoding StrictUtf8 =
            new UTF8Encoding(false, true);

        private readonly PresentationCommandHeader header;
        private readonly byte mode;
        private readonly bool flag;
        private readonly ushort id;
        private readonly float duration;
        private readonly byte red;
        private readonly byte green;
        private readonly byte blue;
        private readonly byte alpha;
        private readonly float x;
        private readonly float y;
        private readonly float z;
        private readonly long actorUniqueId;
        private readonly string objId;
        private readonly string customTag;
        private readonly string name;
        private readonly string text;
        private readonly ulong[] roster;
        private readonly float value;
        private readonly ulong memberId;

        private PresentationCommand(
            PresentationCommandHeader header,
            byte mode,
            bool flag,
            ushort id,
            float duration,
            byte red,
            byte green,
            byte blue,
            byte alpha,
            float x,
            float y,
            float z,
            long actorUniqueId,
            string objId,
            string customTag,
            string name,
            string text,
            ulong[] roster,
            float value,
            ulong memberId)
        {
            this.header = header;
            this.mode = mode;
            this.flag = flag;
            this.id = id;
            this.duration = duration;
            this.red = red;
            this.green = green;
            this.blue = blue;
            this.alpha = alpha;
            this.x = x;
            this.y = y;
            this.z = z;
            this.actorUniqueId = actorUniqueId;
            this.objId = objId;
            this.customTag = customTag;
            this.name = name;
            this.text = text;
            this.roster = roster;
            this.value = value;
            this.memberId = memberId;
        }

        public PresentationCommandHeader Header { get { return header; } }
        public PresentationCommandKind Kind { get { return header.Kind; } }

        /// <summary>The parts this command carries; every other accessor reads the default.</summary>
        public PresentationCommandFields Fields
        {
            get { return PresentationCommandPolicy.GetFields(header.Kind); }
        }

        /// <summary>
        /// The raw mode byte; read the typed accessor of the kind instead:
        /// <see cref="FadeMode"/>, <see cref="FilterKind"/>,
        /// <see cref="IntroMode"/>, <see cref="BubbleColor"/>,
        /// <see cref="AnimatorParamType"/>, <see cref="EnvironmentState"/>,
        /// <see cref="PanelState"/> or <see cref="Voice"/>.
        /// Each answers None for every other kind.
        /// </summary>
        public byte Mode { get { return mode; } }

        public PresentationFadeMode FadeMode
        {
            get
            {
                return header.Kind == PresentationCommandKind.Fade
                    ? (PresentationFadeMode)mode
                    : PresentationFadeMode.None;
            }
        }

        public PresentationFilterKind FilterKind
        {
            get
            {
                return header.Kind == PresentationCommandKind.FilterSet
                    ? (PresentationFilterKind)mode
                    : PresentationFilterKind.None;
            }
        }

        public PresentationIntroMode IntroMode
        {
            get
            {
                return header.Kind == PresentationCommandKind.IntroPlay
                    ? (PresentationIntroMode)mode
                    : PresentationIntroMode.None;
            }
        }

        public PresentationBubbleColor BubbleColor
        {
            get
            {
                return header.Kind == PresentationCommandKind.EffectBubble
                    ? (PresentationBubbleColor)mode
                    : PresentationBubbleColor.None;
            }
        }

        public PresentationAnimatorParamType AnimatorParamType
        {
            get
            {
                return header.Kind == PresentationCommandKind.ActorAnimatorParam
                    ? (PresentationAnimatorParamType)mode
                    : PresentationAnimatorParamType.None;
            }
        }

        public PresentationEnvironmentState EnvironmentState
        {
            get
            {
                return header.Kind == PresentationCommandKind.EnvironmentState
                    ? (PresentationEnvironmentState)mode
                    : PresentationEnvironmentState.None;
            }
        }

        public PresentationPanelState PanelState
        {
            get
            {
                return header.Kind == PresentationCommandKind.IllustrationPanel
                    ? (PresentationPanelState)mode
                    : PresentationPanelState.None;
            }
        }

        public PresentationVoice Voice
        {
            get
            {
                return header.Kind == PresentationCommandKind.CornerTalk
                    ? (PresentationVoice)mode
                    : PresentationVoice.None;
            }
        }

        public bool Flag { get { return flag; } }
        public ushort Id { get { return id; } }
        public float Duration { get { return duration; } }
        public byte Red { get { return red; } }
        public byte Green { get { return green; } }
        public byte Blue { get { return blue; } }
        public byte Alpha { get { return alpha; } }
        public float X { get { return x; } }
        public float Y { get { return y; } }
        public float Z { get { return z; } }
        public long ActorUniqueId { get { return actorUniqueId; } }
        public string ObjId { get { return objId; } }
        public string CustomTag { get { return customTag; } }
        public string Name { get { return name; } }
        public string Text { get { return text; } }
        public int RosterCount { get { return roster.Length; } }

        /// <summary>
        /// The kind's one number: the time of day, a sound group's volume or an
        /// animator parameter's value. Zero for a kind that does not carry it.
        /// </summary>
        public float Value { get { return value; } }

        /// <summary>
        /// The session member whose player avatar the command names, or zero
        /// when its target is not a member or its kind does not carry the
        /// part. What an applier may change with it is described at
        /// <see cref="PresentationCommandFields.Member"/>.
        /// </summary>
        public ulong MemberId { get { return memberId; } }

        /// <summary>
        /// One roster member by position, or zero outside the roster. The array
        /// itself is never handed out: a caller holding it could rewrite a
        /// command that was already checked.
        /// </summary>
        public ulong GetRosterMember(int index)
        {
            return index >= 0 && index < roster.Length ? roster[index] : 0UL;
        }

        /// <summary>
        /// The same command under another sequence number, optionally with its
        /// transition removed. This is how a retained command is replayed to a
        /// peer that starts watching late: it must see the end state, not sit
        /// through a transition that finished before it arrived. A kind without
        /// a duration is copied unchanged apart from the sequence.
        /// </summary>
        public bool TryWithSequence(
            uint sequence,
            bool instant,
            out PresentationCommand command)
        {
            return TryCreate(
                new PresentationCommandHeader(
                    header.SessionEpoch,
                    header.PresentationId,
                    sequence,
                    header.Kind),
                mode,
                flag,
                id,
                instant ? 0f : duration,
                red,
                green,
                blue,
                alpha,
                x,
                y,
                z,
                actorUniqueId,
                objId,
                customTag,
                name,
                text,
                roster,
                value,
                memberId,
                out command);
        }

        /// <summary>
        /// The one place a command comes into existence. Factories and the
        /// decoder both end here, so there is a single definition of "valid".
        /// A part the kind does not carry must hold its default: accepting a
        /// stray value would create a field that is stored but never encoded,
        /// and two machines would then disagree about what the command says.
        /// A released form must hold the default in every part but the one
        /// that releases, and a target named by its member holds no actor
        /// part, for the same reason that a meaning has one form.
        /// </summary>
        internal static bool TryCreate(
            PresentationCommandHeader header,
            byte mode,
            bool flag,
            ushort id,
            float duration,
            byte red,
            byte green,
            byte blue,
            byte alpha,
            float x,
            float y,
            float z,
            long actorUniqueId,
            string objId,
            string customTag,
            string name,
            string text,
            ulong[] roster,
            float value,
            ulong memberId,
            out PresentationCommand command)
        {
            command = null;
            if (!header.IsValid)
                return false;

            PresentationCommandFields fields =
                PresentationCommandPolicy.GetFields(header.Kind);
            PresentationCommandFields required =
                PresentationCommandPolicy.GetRequiredFields(header.Kind);
            objId = objId ?? "";
            customTag = customTag ?? "";
            name = name ?? "";
            text = text ?? "";

            if ((fields & PresentationCommandFields.Mode) != 0)
            {
                if (!IsDefinedMode(header.Kind, mode))
                    return false;
            }
            else if (mode != 0)
            {
                return false;
            }

            if ((fields & PresentationCommandFields.Flag) == 0 && flag)
                return false;

            if ((fields & PresentationCommandFields.Id) != 0)
            {
                if (id == 0)
                    return false;
            }
            else if (id != 0)
            {
                return false;
            }

            if ((fields & PresentationCommandFields.Duration) != 0)
            {
                // Written so that NaN fails: every comparison with NaN is false.
                if (!(duration >= 0f && duration <= MaximumDurationSeconds))
                    return false;
            }
            else if (duration != 0f)
            {
                return false;
            }
            else
            {
                duration = 0f;
            }

            if ((fields & PresentationCommandFields.Color) == 0 &&
                (red != 0 || green != 0 || blue != 0 || alpha != 0))
            {
                return false;
            }

            if ((fields & PresentationCommandFields.Vector) != 0)
            {
                if (!IsFinite(x) || !IsFinite(y) || !IsFinite(z))
                    return false;
            }
            else if (x != 0f || y != 0f || z != 0f)
            {
                return false;
            }
            else
            {
                x = 0f;
                y = 0f;
                z = 0f;
            }

            if ((fields & PresentationCommandFields.Actor) != 0)
            {
                if (((required & PresentationCommandFields.Actor) != 0 &&
                     actorUniqueId == 0L) ||
                    !IsIdentifier(objId) || !IsIdentifier(customTag))
                {
                    return false;
                }
            }
            else if (actorUniqueId != 0L || objId.Length != 0 ||
                     customTag.Length != 0)
            {
                return false;
            }

            if ((fields & PresentationCommandFields.Name) != 0)
            {
                if (((required & PresentationCommandFields.Name) != 0 &&
                     name.Length == 0) ||
                    !IsIdentifier(name))
                {
                    return false;
                }
            }
            else if (name.Length != 0)
            {
                return false;
            }

            if ((fields & PresentationCommandFields.Text) != 0)
            {
                if (((required & PresentationCommandFields.Text) != 0 &&
                     text.Length == 0) ||
                    !FitsUtf8(text, MaximumTextBytes))
                {
                    return false;
                }
            }
            else if (text.Length != 0)
            {
                return false;
            }

            ulong[] members;
            if ((fields & PresentationCommandFields.Roster) != 0)
            {
                if (!IsRoster(roster))
                    return false;

                // Copied: the caller keeps its array and may change it later.
                members = (ulong[])roster.Clone();
            }
            else if (roster != null && roster.Length != 0)
            {
                return false;
            }
            else
            {
                members = new ulong[0];
            }

            if ((fields & PresentationCommandFields.Value) != 0)
            {
                if (!IsValueInRange(header.Kind, mode, value))
                    return false;
            }
            else if (value != 0f)
            {
                return false;
            }
            else
            {
                value = 0f;
            }

            // Zero is "no member" wherever the part is carried; which kinds
            // need one, and with what beside it, is the target rule below.
            if ((fields & PresentationCommandFields.Member) == 0 && memberId != 0UL)
                return false;

            // A music override needs a part in some forms only. One that
            // turns on must name its track; one that turns off names the
            // track it removes, or nothing in the stop-all form.
            if (header.Kind == PresentationCommandKind.MusicOverride && flag &&
                name.Length == 0)
            {
                return false;
            }

            if (!IsTargetForm(header.Kind, actorUniqueId, objId, customTag, memberId,
                    name, x, y, z))
            {
                return false;
            }

            // A released form says "follow this machine's own world state" and
            // nothing more. A name, a value or a vector beside it would be a
            // second form of the same meaning, so each must be the default,
            // positive zero included: negative zero is another byte form.
            if (PresentationCommandPolicy.IsReleasedForm(header.Kind, mode, flag) &&
                (name.Length != 0 || !IsPositiveZero(value) || !IsPositiveZero(x) ||
                 !IsPositiveZero(y) || !IsPositiveZero(z)))
            {
                return false;
            }

            command = new PresentationCommand(
                header,
                mode,
                flag,
                id,
                duration,
                red,
                green,
                blue,
                alpha,
                x,
                y,
                z,
                actorUniqueId,
                objId,
                customTag,
                name,
                text,
                members,
                value,
                memberId);
            return true;
        }

        /// <summary>
        /// The target rules of the kinds that may name a player avatar. A
        /// member has no unique id and a world object no member id, so a
        /// command names at most one of the two, and a target named by its
        /// member holds an empty object id and custom tag: one target has
        /// one form.
        /// <list type="bullet">
        /// <item>The actor kinds and a timed cinematic name exactly one
        /// target: a world object by its non-zero unique id, or a
        /// member.</item>
        /// <item>A cinematic flight names exactly one: a world object, a
        /// member or a named scene object.</item>
        /// <item>A flight to a target names at most one of a world object
        /// and a member, and its name and position stay fallbacks.</item>
        /// <item>A bubble that names a member stacks over that member's
        /// avatar, as the game's <c>ShowStackedHP(player, ...)</c> does, so
        /// its vector is (0, 0, 0) in positive zero. Without one, the vector
        /// is the world position.</item>
        /// </list>
        /// Neither, where one target is needed, names nothing; two name two.
        /// A kind with no rule here carries no member.
        /// </summary>
        private static bool IsTargetForm(
            PresentationCommandKind kind,
            long actorUniqueId,
            string objId,
            string customTag,
            ulong memberId,
            string name,
            float x,
            float y,
            float z)
        {
            bool actor = actorUniqueId != 0L;
            bool member = memberId != 0UL;
            if (member && (actor || objId.Length != 0 || customTag.Length != 0))
                return false;

            switch (kind)
            {
                case PresentationCommandKind.CameraCinematics:
                case PresentationCommandKind.ActorWalkTo:
                case PresentationCommandKind.ActorFacing:
                case PresentationCommandKind.ActorAnimation:
                case PresentationCommandKind.ActorCarry:
                case PresentationCommandKind.ActorFinalPose:
                case PresentationCommandKind.ActorAnimatorParam:
                    return actor || member;
                case PresentationCommandKind.CameraCinematicFly:
                    return (actor ? 1 : 0) + (member ? 1 : 0) + (name.Length != 0 ? 1 : 0) == 1;
                case PresentationCommandKind.EffectBubble:
                    return !member ||
                           (IsPositiveZero(x) && IsPositiveZero(y) && IsPositiveZero(z));
                default:
                    // A flight to a target, whose at-most-one rule was
                    // answered above, or a kind that carries no member.
                    return true;
            }
        }

        /// <summary>
        /// The UTF-8 form of a string that was already accepted, for the codec.
        /// Null when it has none, which cannot happen for a string a command
        /// holds, but is answered instead of thrown all the same.
        /// </summary>
        internal static byte[] ToUtf8(string value)
        {
            try
            {
                return StrictUtf8.GetBytes(value ?? "");
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        /// <summary>
        /// Strict decode of peer bytes: malformed UTF-8 is a refusal (null), not
        /// an exception and not a replacement character.
        /// </summary>
        internal static string FromUtf8(byte[] buffer, int offset, int count)
        {
            try
            {
                return StrictUtf8.GetString(buffer, offset, count);
            }
            catch (ArgumentException)
            {
                // DecoderFallbackException: not UTF-8.
                return null;
            }
        }

        private static bool IsDefinedMode(PresentationCommandKind kind, byte mode)
        {
            switch (kind)
            {
                case PresentationCommandKind.Fade:
                    return PresentationCommandPolicy.IsDefinedFadeMode(
                        (PresentationFadeMode)mode);
                case PresentationCommandKind.FilterSet:
                    return PresentationCommandPolicy.IsDefinedFilter(
                        (PresentationFilterKind)mode);
                case PresentationCommandKind.IntroPlay:
                    return PresentationCommandPolicy.IsDefinedIntroMode(
                        (PresentationIntroMode)mode);
                case PresentationCommandKind.EffectBubble:
                    return PresentationCommandPolicy.IsDefinedBubbleColor(
                        (PresentationBubbleColor)mode);
                case PresentationCommandKind.ActorAnimatorParam:
                    return PresentationCommandPolicy.IsDefinedAnimatorParamType(
                        (PresentationAnimatorParamType)mode);
                case PresentationCommandKind.EnvironmentState:
                    return PresentationCommandPolicy.IsDefinedEnvironmentState(
                        (PresentationEnvironmentState)mode);
                case PresentationCommandKind.IllustrationPanel:
                    return PresentationCommandPolicy.IsDefinedPanelState(
                        (PresentationPanelState)mode);
                case PresentationCommandKind.CornerTalk:
                    return PresentationCommandPolicy.IsDefinedVoice(
                        (PresentationVoice)mode);
                default:
                    // A kind that carries a mode nobody defined a list for.
                    return false;
            }
        }

        /// <summary>
        /// The range of a carried value, by kind. Every comparison is written
        /// so that NaN fails it, and the mode has already been checked.
        /// <list type="bullet">
        /// <item>A time of day lies in -1..1, the game's
        /// <c>TimeOfDay.time_of_day</c>.</item>
        /// <item>A sound group's volume lies in 0..1.</item>
        /// <item>An animator parameter depends on its type: a float is any
        /// finite value; an integer is a whole number of at most 2^24 either
        /// way, which a float holds exactly; a bool is exactly 0 or 1, the two
        /// values the game reads as false and true. Negative zero is refused
        /// for both, so each whole number has one byte form.</item>
        /// </list>
        /// </summary>
        private static bool IsValueInRange(PresentationCommandKind kind, byte mode, float value)
        {
            switch (kind)
            {
                case PresentationCommandKind.PseudoTime:
                    return value >= -1f && value <= 1f;
                case PresentationCommandKind.AudioGroupVolume:
                    return value >= 0f && value <= 1f;
                case PresentationCommandKind.ActorAnimatorParam:
                    switch ((PresentationAnimatorParamType)mode)
                    {
                        case PresentationAnimatorParamType.Float:
                            return IsFinite(value);
                        case PresentationAnimatorParamType.Int:
                            return value >= -MaximumAnimatorInteger &&
                                   value <= MaximumAnimatorInteger &&
                                   value == Math.Truncate(value) &&
                                   !IsNegativeZero(value);
                        case PresentationAnimatorParamType.Bool:
                            return IsPositiveZero(value) || value == 1f;
                        default:
                            return false;
                    }
                default:
                    // A kind that carries a value nobody defined a range for.
                    return false;
            }
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        /// <summary>Zero with the sign bit clear, by its bit pattern.</summary>
        private static bool IsPositiveZero(float value)
        {
            return BitConverter.ToInt32(BitConverter.GetBytes(value), 0) == 0;
        }

        private static bool IsNegativeZero(float value)
        {
            return value == 0f && !IsPositiveZero(value);
        }

        /// <summary>
        /// A name, object id or custom tag: it fits, it is encodable and it has
        /// no character of the Unicode categories Cc (control), Cf (format), Zl
        /// (line separator) or Zp (paragraph separator), whether a single unit
        /// or a surrogate pair. Identifiers are compared and logged, and a line
        /// break, a NUL or a direction override inside one is never legitimate:
        /// no name in the game holds one.
        /// </summary>
        private static bool IsIdentifier(string value)
        {
            for (int index = 0; index < value.Length; index++)
            {
                switch (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(value, index))
                {
                    case System.Globalization.UnicodeCategory.Control:
                    case System.Globalization.UnicodeCategory.Format:
                    case System.Globalization.UnicodeCategory.LineSeparator:
                    case System.Globalization.UnicodeCategory.ParagraphSeparator:
                        return false;
                }

                if (char.IsHighSurrogate(value[index]) && index + 1 < value.Length &&
                    char.IsLowSurrogate(value[index + 1]))
                {
                    index++;
                }
            }

            return FitsUtf8(value, MaximumIdBytes);
        }

        /// <summary>
        /// Whether a name, object id or custom tag can be carried as it is: by
        /// the same rule the factories and the codec apply. Null is not.
        /// </summary>
        internal static bool IsCarriableIdentifier(string value)
        {
            return value != null && IsIdentifier(value);
        }

        private static bool FitsUtf8(string value, int maximumBytes)
        {
            // Every UTF-16 unit needs at least one byte, so a longer string
            // cannot fit and is refused before any encoding work is done.
            if (value.Length > maximumBytes)
                return false;

            try
            {
                return StrictUtf8.GetByteCount(value) <= maximumBytes;
            }
            catch (ArgumentException)
            {
                // An unpaired surrogate has no UTF-8 form.
                return false;
            }
        }

        /// <summary>
        /// One to four members, none zero, none twice. Order is the content: a
        /// member's position is its place in the formation.
        /// </summary>
        private static bool IsRoster(ulong[] roster)
        {
            if (roster == null || roster.Length == 0 ||
                roster.Length > MaximumRosterMembers)
            {
                return false;
            }

            for (int index = 0; index < roster.Length; index++)
            {
                if (roster[index] == 0UL)
                    return false;

                for (int earlier = 0; earlier < index; earlier++)
                {
                    if (roster[earlier] == roster[index])
                        return false;
                }
            }

            return true;
        }

        private static bool Create(
            ulong sessionEpoch,
            uint presentationId,
            uint sequence,
            PresentationCommandKind kind,
            byte mode,
            bool flag,
            ushort id,
            float duration,
            float x,
            float y,
            float z,
            long actorUniqueId,
            string objId,
            string customTag,
            string name,
            string text,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence, kind,
                mode, flag, id, duration, x, y, z,
                actorUniqueId, objId, customTag, 0UL, name, text, 0f, out command);
        }

        private static bool Create(
            ulong sessionEpoch,
            uint presentationId,
            uint sequence,
            PresentationCommandKind kind,
            byte mode,
            bool flag,
            ushort id,
            float duration,
            float x,
            float y,
            float z,
            long actorUniqueId,
            string objId,
            string customTag,
            ulong memberId,
            string name,
            string text,
            float value,
            out PresentationCommand command)
        {
            return TryCreate(
                new PresentationCommandHeader(
                    sessionEpoch,
                    presentationId,
                    sequence,
                    kind),
                mode,
                flag,
                id,
                duration,
                0,
                0,
                0,
                0,
                x,
                y,
                z,
                actorUniqueId,
                objId,
                customTag,
                name,
                text,
                null,
                value,
                memberId,
                out command);
        }

        /// <summary>Opens a presentation: the script it shows and where it started.</summary>
        public static bool TrySessionBegin(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string scriptName, float x, float y, float z,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.SessionBegin,
                0, false, 0, 0f, x, y, z, 0L, "", "", scriptName, "", out command);
        }

        /// <summary>
        /// Closes a presentation. The code says why; its list belongs to the
        /// cleanup ledger, and here it is only required to be set.
        /// </summary>
        public static bool TrySessionEnd(
            ulong sessionEpoch, uint presentationId, uint sequence,
            ushort endCauseCode,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.SessionEnd,
                0, false, endCauseCode, 0f, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        public static bool TryCleanup(
            ulong sessionEpoch, uint presentationId, uint sequence,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.Cleanup,
                0, false, 0, 0f, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        public static bool TryLetterbox(
            ulong sessionEpoch, uint presentationId, uint sequence,
            bool on, float duration,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.Letterbox,
                0, on, 0, duration, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        /// <summary>
        /// The target may be a world object, a member's avatar, a named point
        /// or a bare position, so none of the target parts is required. It
        /// names at most one of a world object and a member; a member comes
        /// without the actor's object id and tag, and the name and the
        /// position stay fallbacks beside either.
        /// </summary>
        public static bool TryCameraFlyTo(
            ulong sessionEpoch, uint presentationId, uint sequence,
            long targetUniqueId, string targetObjId, string targetCustomTag,
            ulong targetMemberId, string targetName, float x, float y, float z, float duration,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.CameraFlyTo,
                0, false, 0, duration, x, y, z,
                targetUniqueId, targetObjId, targetCustomTag, targetMemberId, targetName, "", 0f,
                out command);
        }

        public static bool TryCameraFlyBack(
            ulong sessionEpoch, uint presentationId, uint sequence,
            float duration,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.CameraFlyBack,
                0, false, 0, duration, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        /// <summary>
        /// Flies the camera to the game's target object: a world object, named
        /// by its actor parts, a player avatar, named by its member, or a
        /// named scene object, named by <paramref name="targetName"/>. Exactly
        /// one of the three is given, and the actor counts as given when its
        /// unique id is not zero. An object id or a custom tag without one is
        /// a fallback address beside the name, as for
        /// <see cref="PresentationCommandKind.CameraFlyTo"/>, and the position
        /// is the fallback where a receiver resolves no target. A member comes
        /// without either string.
        /// <c>Flow_CameraCinematicFly</c> keeps the last non-zero duration,
        /// 0.7 s at first, so a sender sends the duration the node uses, and a
        /// node without a target flies back: it is a
        /// <see cref="PresentationCommandKind.CameraFlyBack"/> of 0.7 s.
        /// </summary>
        public static bool TryCameraCinematicFly(
            ulong sessionEpoch, uint presentationId, uint sequence,
            long targetUniqueId, string targetObjId, string targetCustomTag,
            ulong targetMemberId, string targetName, float x, float y, float z, float duration,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.CameraCinematicFly,
                0, false, 0, duration, x, y, z,
                targetUniqueId, targetObjId, targetCustomTag, targetMemberId, targetName, "", 0f,
                out command);
        }

        /// <summary>
        /// A timed cinematic: the camera eases to the target in one second,
        /// holds it for <paramref name="holdSeconds"/> and ends by itself, so
        /// the command is a one-shot. <c>Flow_CameraCinematics</c> falls back
        /// to the graph's own object when no target is wired; the sender
        /// resolves that, so a target is required: a world object by its
        /// unique id, or, when that object is a player avatar, its member,
        /// exactly one. The game refuses a cinematic while another plays, and
        /// an applier does the same.
        /// </summary>
        public static bool TryCameraCinematics(
            ulong sessionEpoch, uint presentationId, uint sequence,
            long targetUniqueId, string targetObjId, string targetCustomTag,
            ulong targetMemberId, float holdSeconds,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.CameraCinematics,
                0, false, 0, holdSeconds, 0f, 0f, 0f,
                targetUniqueId, targetObjId, targetCustomTag, targetMemberId, "", "", 0f,
                out command);
        }

        /// <summary>
        /// Shakes the camera with the game's preset of that name,
        /// <c>shake_small</c> unless the node says otherwise: the preset asset
        /// holds the amplitude and the duration. The boulder sound the node
        /// plays unless muted is a separate
        /// <see cref="PresentationCommandKind.AudioCue"/>. The node also
        /// vibrates the gamepad; that is the initiator's own input feedback,
        /// so no command carries it and an observer is not vibrated.
        /// </summary>
        public static bool TryCameraShake(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string presetName,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.CameraShake,
                0, false, 0, 0f, 0f, 0f, 0f, 0L, "", "", presetName, "", out command);
        }

        public static bool TryFade(
            ulong sessionEpoch, uint presentationId, uint sequence,
            PresentationFadeMode fadeMode, float duration,
            byte red, byte green, byte blue, byte alpha,
            out PresentationCommand command)
        {
            return TryCreate(
                new PresentationCommandHeader(
                    sessionEpoch,
                    presentationId,
                    sequence,
                    PresentationCommandKind.Fade),
                (byte)fadeMode, false, 0, duration, red, green, blue, alpha,
                0f, 0f, 0f, 0L, "", "", "", "", null, 0f, 0UL, out command);
        }

        public static bool TryFilterSet(
            ulong sessionEpoch, uint presentationId, uint sequence,
            PresentationFilterKind filter, bool on,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.FilterSet,
                (byte)filter, on, 0, 0f, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        /// <summary>The name may be empty: hiding does not have to repeat it.</summary>
        public static bool TryIllustrationShow(
            ulong sessionEpoch, uint presentationId, uint sequence,
            bool visible, string illustrationName, float duration,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.IllustrationShow,
                0, visible, 0, duration, 0f, 0f, 0f, 0L, "", "", illustrationName, "", out command);
        }

        /// <summary>
        /// Opens the illustration panel on its dark background or without it,
        /// or closes it. It carries no text: the panel's one label belongs to
        /// the Subtitle slot, whichever node set it. The game's open and close
        /// also clear the label and the illustration, so a sender emits a
        /// <see cref="PresentationCommandKind.SubtitleHide"/> and an
        /// <see cref="PresentationCommandKind.IllustrationShow"/> that is not
        /// visible beside the panel command; each of the three keeps its own
        /// slot. It emits the three only when the game's open or close ran,
        /// because a node asked to open an open panel, or to close a closed
        /// one, only logs an error. A summary lists the illustration before
        /// the panel, so an applier applies a restored panel first, or
        /// applies the illustration and subtitle slots again after opening it.
        /// </summary>
        public static bool TryIllustrationPanel(
            ulong sessionEpoch, uint presentationId, uint sequence,
            PresentationPanelState state,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.IllustrationPanel,
                (byte)state, false, 0, 0f, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        public static bool TrySubtitleShow(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string text,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.SubtitleShow,
                0, false, 0, 0f, 0f, 0f, 0f, 0L, "", "", "", text, out command);
        }

        public static bool TrySubtitleHide(
            ulong sessionEpoch, uint presentationId, uint sequence,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.SubtitleHide,
                0, false, 0, 0f, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        public static bool TryPerspectiveText(
            ulong sessionEpoch, uint presentationId, uint sequence,
            bool on, string text,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.PerspectiveText,
                0, on, 0, 0f, 0f, 0f, 0f, 0L, "", "", "", text, out command);
        }

        /// <summary>
        /// A corner line, as <c>CornerTalkGUI.Say</c> shows it: the voice
        /// whose blabber plays, the speaker's sprite and the text. An empty
        /// sprite is the game's default, <c>ui_phone_call_red_eye</c>.
        /// </summary>
        public static bool TryCornerTalk(
            ulong sessionEpoch, uint presentationId, uint sequence,
            PresentationVoice voice, string speakerSprite, string text,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.CornerTalk,
                (byte)voice, false, 0, 0f, 0f, 0f, 0f, 0L, "", "", speakerSprite, text, out command);
        }

        public static bool TryCornerTalkHide(
            ulong sessionEpoch, uint presentationId, uint sequence,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.CornerTalkHide,
                0, false, 0, 0f, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        public static bool TryTutorial(
            ulong sessionEpoch, uint presentationId, uint sequence,
            ushort tutorialId, bool shown,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.Tutorial,
                0, shown, tutorialId, 0f, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        /// <summary>The flag is "hidden": set is the state a cleanup has to undo.</summary>
        public static bool TryHudVisibility(
            ulong sessionEpoch, uint presentationId, uint sequence,
            bool hidden,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.HudVisibility,
                0, hidden, 0, 0f, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        /// <summary>
        /// Only a looping cue stays in the looping-sound set; a cue that plays
        /// once is heard and gone, and a late peer is not sent it.
        /// </summary>
        public static bool TryAudioCue(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string soundName, bool looping,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.AudioCue,
                0, looping, 0, 0f, 0f, 0f, 0f, 0L, "", "", soundName, "", out command);
        }

        /// <summary>
        /// Stops every instance of a sound: at once with a zero duration, as
        /// <c>Flow_StopSound</c> does without its fade, or fading it out over
        /// the duration, as it does with one.
        /// </summary>
        public static bool TryAudioStop(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string soundName, float fadeSeconds,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.AudioStop,
                0, false, 0, fadeSeconds, 0f, 0f, 0f, 0L, "", "", soundName, "", out command);
        }

        /// <summary>
        /// The game keeps its override tracks as a stack: playing one removes
        /// it if listed and puts it on top, and the top one plays. On, the
        /// command pushes <paramref name="trackName"/>, which it must name:
        /// the game would push an empty id as well, but that form is refused,
        /// so a sender drops it. Off, it removes that track, or with no name
        /// it is the stop-all form: it removes every override this
        /// presentation added. The game's own empty id, sent with play off,
        /// clears the whole list, but that list also holds the zone's and an
        /// NPC's overrides, so an applier removes only the tracks it added.
        /// The game also defers stopping a top track that has played for less
        /// than its minimum time; that timing is the applier's, not the
        /// command's.
        /// </summary>
        public static bool TryMusicOverride(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string trackName, bool on,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.MusicOverride,
                0, on, 0, 0f, 0f, 0f, 0f, 0L, "", "", trackName, "", out command);
        }

        public static bool TryMusicPlay(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string trackName,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.MusicPlay,
                0, false, 0, 0f, 0f, 0f, 0f, 0L, "", "", trackName, "", out command);
        }

        /// <summary>The flag is the low-pass state of the mixer.</summary>
        public static bool TryAudioMixer(
            ulong sessionEpoch, uint presentationId, uint sequence,
            bool lowpass, float duration,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.AudioMixer,
                0, lowpass, 0, duration, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        public static bool TryEffectOneShot(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string effectName, float x, float y, float z,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.EffectOneShot,
                0, false, 0, 0f, x, y, z, 0L, "", "", effectName, "", out command);
        }

        /// <summary>
        /// Walks or runs an actor to a position. Like the other five kinds
        /// that move or pose one actor, it names exactly one target: a world
        /// object by its non-zero unique id, with its object id and tag, or a
        /// player avatar by its member id, with no actor part. What a command
        /// that names a member may change is described at
        /// <see cref="PresentationCommandFields.Member"/>.
        /// </summary>
        public static bool TryActorWalkTo(
            ulong sessionEpoch, uint presentationId, uint sequence,
            long actorUniqueId, string objId, string customTag, ulong memberId,
            float x, float y, float z, bool run,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.ActorWalkTo,
                0, run, 0, 0f, x, y, z, actorUniqueId, objId, customTag, memberId, "", "", 0f,
                out command);
        }

        /// <summary>
        /// The three floats are the direction the actor turns to. The target
        /// is a world object or a member, as for <see cref="TryActorWalkTo"/>.
        /// </summary>
        public static bool TryActorFacing(
            ulong sessionEpoch, uint presentationId, uint sequence,
            long actorUniqueId, string objId, string customTag, ulong memberId,
            float x, float y, float z,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.ActorFacing,
                0, false, 0, 0f, x, y, z, actorUniqueId, objId, customTag, memberId, "", "", 0f,
                out command);
        }

        /// <summary>
        /// The target is a world object or a member, as for
        /// <see cref="TryActorWalkTo"/>.
        /// </summary>
        public static bool TryActorAnimation(
            ulong sessionEpoch, uint presentationId, uint sequence,
            long actorUniqueId, string objId, string customTag, ulong memberId,
            string animationName,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.ActorAnimation,
                0, false, 0, 0f, 0f, 0f, 0f,
                actorUniqueId, objId, customTag, memberId, animationName, "", 0f, out command);
        }

        /// <summary>
        /// The item may be empty: putting something down does not have to name
        /// it. The target is a world object or a member, as for
        /// <see cref="TryActorWalkTo"/>, and the checkpoint keeps one entry per
        /// target, so a unique id and a member id of the same number are two.
        /// </summary>
        public static bool TryActorCarry(
            ulong sessionEpoch, uint presentationId, uint sequence,
            long actorUniqueId, string objId, string customTag, ulong memberId,
            bool carrying, string itemName,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.ActorCarry,
                0, carrying, 0, 0f, 0f, 0f, 0f,
                actorUniqueId, objId, customTag, memberId, itemName, "", 0f, out command);
        }

        /// <summary>
        /// Where an actor is left when the scene lets go of it, and in which
        /// pose. The target is a world object or a member, as for
        /// <see cref="TryActorWalkTo"/>, keyed by target as for
        /// <see cref="TryActorCarry"/>.
        /// </summary>
        public static bool TryActorFinalPose(
            ulong sessionEpoch, uint presentationId, uint sequence,
            long actorUniqueId, string objId, string customTag, ulong memberId,
            float x, float y, float z, string poseName,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.ActorFinalPose,
                0, false, 0, 0f, x, y, z,
                actorUniqueId, objId, customTag, memberId, poseName, "", 0f, out command);
        }

        /// <summary>
        /// Places the party around an anchor. The roster is the ordered list of
        /// members; a member's position in it is its place. The formation code's
        /// list belongs to the formation calculator and is only required to be
        /// set here. Whether a listed member belongs to the session is not
        /// this command's to say: the shadow receiver refuses a roster that
        /// names anyone outside its session before a checkpoint takes it.
        /// </summary>
        public static bool TryFormationAssign(
            ulong sessionEpoch, uint presentationId, uint sequence,
            ushort formationCode, float x, float y, float z, ulong[] roster,
            out PresentationCommand command)
        {
            return TryCreate(
                new PresentationCommandHeader(
                    sessionEpoch,
                    presentationId,
                    sequence,
                    PresentationCommandKind.FormationAssign),
                0, false, formationCode, 0f, 0, 0, 0, 0,
                x, y, z, 0L, "", "", "", "", roster, 0f, 0UL, out command);
        }

        /// <summary>
        /// Plays the game's intro. <c>Intro.ShowIntro</c> switches the mixer to
        /// a low-pass snapshot whenever it shows the intro, so an applier owes
        /// the intro object and the mixer. It owes the music as a precaution:
        /// the game's node tells <c>ShowIntro</c> not to stop the playlists,
        /// but the call stops every playlist by default, and the obligation
        /// table errs towards owing.
        /// </summary>
        public static bool TryIntroPlay(
            ulong sessionEpoch, uint presentationId, uint sequence,
            PresentationIntroMode introMode,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.IntroPlay,
                (byte)introMode, false, 0, 0f, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        /// <summary>A paused playlist stays paused until a command unpauses it.</summary>
        public static bool TryPlaylistPause(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string playlistName, bool paused,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.PlaylistPause,
                0, paused, 0, 0f, 0f, 0f, 0f, 0L, "", "", playlistName, "", out command);
        }

        /// <summary>
        /// The clip the ambient playlist plays. An empty clip stops the ambient,
        /// which is a value too: it differs from the observer's own ambient.
        /// </summary>
        public static bool TryAmbientPlay(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string clipName,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.AmbientPlay,
                0, false, 0, 0f, 0f, 0f, 0f, 0L, "", "", clipName, "", out command);
        }

        /// <summary>Fades one sound group to a volume in 0..1 over the duration.</summary>
        public static bool TryAudioGroupVolume(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string groupName, float volume, float duration,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.AudioGroupVolume,
                0, false, 0, duration, 0f, 0f, 0f, 0L, "", "", 0UL, groupName, "", volume,
                out command);
        }

        /// <summary>
        /// Transitions the mixer to a named snapshot. The low-pass flag of
        /// <see cref="PresentationCommandKind.AudioMixer"/> is a separate
        /// slot: the game sets it through an exposed parameter, not a snapshot.
        /// </summary>
        public static bool TryAudioSnapshot(
            ulong sessionEpoch, uint presentationId, uint sequence,
            string snapshotName, float duration,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.AudioSnapshot,
                0, false, 0, duration, 0f, 0f, 0f, 0L, "", "", snapshotName, "", out command);
        }

        /// <summary>
        /// A floating text bubble in one of the game's colours. Without a
        /// member it floats at the world position. With one it stacks over
        /// that member's avatar, as the game's <c>ShowStackedHP(player, ...)</c>
        /// shows one, and the position holds zeros: the avatar is where it is.
        /// </summary>
        public static bool TryEffectBubble(
            ulong sessionEpoch, uint presentationId, uint sequence,
            PresentationBubbleColor color, ulong memberId, float x, float y, float z, string text,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.EffectBubble,
                (byte)color, false, 0, 0f, x, y, z, 0L, "", "", memberId, "", text, 0f, out command);
        }

        /// <summary>
        /// Sets one parameter on the animators of a world object or a member's
        /// avatar; the target is one of the two, as for
        /// <see cref="TryActorWalkTo"/>. A set member is the target and the
        /// parameter name together: the same name on two targets, or two names
        /// on one target, are two parameters, and a unique id and a member id
        /// of the same number are two targets.
        /// </summary>
        public static bool TryActorAnimatorParam(
            ulong sessionEpoch, uint presentationId, uint sequence,
            long actorUniqueId, string objId, string customTag, ulong memberId,
            string parameterName, PresentationAnimatorParamType type, float value,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.ActorAnimatorParam,
                (byte)type, false, 0, 0f, 0f, 0f, 0f,
                actorUniqueId, objId, customTag, memberId, parameterName, "", value, out command);
        }

        /// <summary>
        /// Holds the environment engine in a state, or releases it so the
        /// observer follows its own world state again.
        /// </summary>
        public static bool TryEnvironmentState(
            ulong sessionEpoch, uint presentationId, uint sequence,
            PresentationEnvironmentState state,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.EnvironmentState,
                (byte)state, false, 0, 0f, 0f, 0f, 0f, 0L, "", "", "", "", out command);
        }

        /// <summary>
        /// Holds an environment preset; held with an empty name, no preset.
        /// Released, it carries no name.
        /// </summary>
        public static bool TryEnvironmentPreset(
            ulong sessionEpoch, uint presentationId, uint sequence,
            bool held, string presetName,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.EnvironmentPreset,
                0, held, 0, 0f, 0f, 0f, 0f, 0L, "", "", presetName, "", out command);
        }

        /// <summary>
        /// Holds a time of day in -1..1 on screen. Released, it carries zero.
        /// </summary>
        public static bool TryPseudoTime(
            ulong sessionEpoch, uint presentationId, uint sequence,
            bool held, float timeOfDay,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.PseudoTime,
                0, held, 0, 0f, 0f, 0f, 0f, 0L, "", "", 0UL, "", "", timeOfDay, out command);
        }

        /// <summary>
        /// Holds forced rain, wind and fog values. Released, it carries zeros.
        /// </summary>
        public static bool TryWeatherOverride(
            ulong sessionEpoch, uint presentationId, uint sequence,
            bool forced, float rain, float wind, float fog,
            out PresentationCommand command)
        {
            return Create(sessionEpoch, presentationId, sequence,
                PresentationCommandKind.WeatherOverride,
                0, forced, 0, 0f, rain, wind, fog, 0L, "", "", "", "", out command);
        }
    }
}
