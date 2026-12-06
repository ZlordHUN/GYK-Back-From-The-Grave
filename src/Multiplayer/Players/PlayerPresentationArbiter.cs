namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The lane that currently decides a remote avatar's pose. Zero is the
    /// refused value: an arbiter that is not bound to a sender, or has no
    /// ordered action yet, has no owner and nothing may be applied for it.
    /// </summary>
    internal enum PresentationOwner : byte
    {
        None = 0,
        Generic = 1,
        Fishing = 2,
        Formation = 3
    }

    /// <summary>
    /// Answer to one ordered-action observation. Zero is the refusal, so a
    /// caller that forgets to look at the answer treats the sample as refused.
    /// </summary>
    internal enum PresentationObservation : byte
    {
        Refused = 0,
        SameAction = 1,
        NewAction = 2
    }

    /// <summary>
    /// Verdict on one raw visual packet that the visual lane has already
    /// written. Zero is the refusal, so a caller that forgets to look at the
    /// answer asks for nothing more. The packet's entries are never withheld
    /// by this verdict: it only says whether the current owner's pose must be
    /// applied again after they landed.
    /// </summary>
    internal enum RawVisualVerdict : byte
    {
        Refused = 0,
        Apply = 1,
        ApplyThenReassert = 2
    }

    /// <summary>
    /// Where a bespoke pose (fishing, formation, an animator-only state) was
    /// captured: the sender incarnation, the movement ActionSequence the pose
    /// was captured under, the pose's own counter and the lane that owns it.
    ///
    /// The action identity orders a pose against the generic action stream
    /// (the same domain as <see cref="PlayerPresentationArbiter.ActionSequence"/>).
    /// The pose counter orders one pose against another. The two are separate
    /// fields so a pose never compares a pose counter with a movement sequence.
    ///
    /// Callers that cannot stamp a pose pass <see cref="Unknown"/>, and
    /// ownership is decided as it was before stamps existed. A stamp with any
    /// part missing, or with no real owner, is neither known nor unknown. It is
    /// refused rather than read as unknown, because unknown is the permissive
    /// case.
    /// </summary>
    internal struct PoseStamp
    {
        internal readonly ulong SenderNonce;
        internal readonly uint ActionSequence;
        internal readonly uint PoseSequence;
        internal readonly PresentationOwner OwnerKind;

        private PoseStamp(ulong senderNonce, uint actionSequence, uint poseSequence, PresentationOwner ownerKind)
        {
            SenderNonce = senderNonce;
            ActionSequence = actionSequence;
            PoseSequence = poseSequence;
            OwnerKind = ownerKind;
        }

        /// <summary>
        /// True when the incarnation, the action identity and the pose counter
        /// are set and the owner is a real lane (generic, fishing or formation).
        /// </summary>
        internal bool IsKnown =>
            SenderNonce != 0UL && ActionSequence != 0U && PoseSequence != 0U &&
            OwnerKind >= PresentationOwner.Generic && OwnerKind <= PresentationOwner.Formation;

        /// <summary>True when no part is set: the lane has no stamp to offer.</summary>
        internal bool IsUnknown => SenderNonce == 0UL && ActionSequence == 0U && PoseSequence == 0U &&
            OwnerKind == PresentationOwner.None;

        /// <summary>The stamp of a lane that cannot be ordered against the action stream.</summary>
        internal static PoseStamp Unknown => default(PoseStamp);

        /// <summary>
        /// A stamp for a pose of <paramref name="ownerKind"/>, captured under
        /// the movement action <paramref name="actionSequence"/> at pose
        /// counter <paramref name="poseSequence"/> of <paramref name="senderNonce"/>.
        /// </summary>
        internal static PoseStamp At(ulong senderNonce, uint actionSequence, uint poseSequence,
            PresentationOwner ownerKind) =>
            new PoseStamp(senderNonce, actionSequence, poseSequence, ownerKind);

        /// <summary>
        /// The stamp of a frame that carries pose fields. A zero action
        /// sequence means the sender had no movement action when it captured
        /// the pose, so the pose cannot be ordered against the action stream
        /// and is <see cref="Unknown"/> (decision AA). The incarnation is
        /// still checked against the bound sender by
        /// <see cref="PlayerPresentationArbiter.ConfirmStamp"/>.
        /// </summary>
        internal static PoseStamp FromFrame(ulong senderNonce, uint actionSequence, uint poseSequence,
            PresentationOwner ownerKind) =>
            actionSequence == 0U ? Unknown : At(senderNonce, actionSequence, poseSequence, ownerKind);

        /// <summary>
        /// Pose-against-pose order for two stamps of the same sender
        /// incarnation: <paramref name="incoming"/> may replace
        /// <paramref name="held"/> only when its pose counter is not older.
        /// The counter wraps like the fishing sequence, so the comparison is
        /// by signed difference. Both must carry a pose counter; a zero
        /// counter is never ordered.
        /// </summary>
        internal static bool IsPoseNotOlder(PoseStamp held, PoseStamp incoming) =>
            held.PoseSequence != 0U && incoming.PoseSequence != 0U &&
            unchecked((int)(incoming.PoseSequence - held.PoseSequence)) >= 0;
    }

    /// <summary>
    /// Decides, for one remote avatar, which lane may write its pose: the
    /// ordered generic action stream, the fishing presentation, or the intro
    /// formation.
    ///
    /// These three used to be coordinated by checks spread over the receive
    /// and replay paths, each reading the other lanes' flags at the moment it
    /// ran. That left the rules implicit: which lane wins, what a suspended
    /// generic action must do when the other lane lets go, and what survives a
    /// reconnect, a restart on the same avatar or a replaced world. This class
    /// states them once so they can be executed without the game.
    ///
    /// The rules are:
    /// a binding names exactly one sender incarnation on one avatar, and any
    /// change of it forgets everything remembered for the previous one;
    /// the generic stream only moves forward, and a new action identity
    /// retires what was remembered about the previous action;
    /// while fishing or formation holds the avatar the generic action is kept
    /// but not applied, and it is applied once, newest only, after the last
    /// holder lets go;
    /// an animator-only state belongs to the action it was shown on and is
    /// dropped when that action ends or the avatar starts moving.
    ///
    /// This is bookkeeping only. It performs no player lookup, no native
    /// write and no logging, reads no clock, and takes every identity from
    /// its caller, which must already have authenticated the sender and
    /// proved the avatar current. Its state is a fixed set of fields: nothing
    /// here grows with what a peer sends. An input it cannot order is refused
    /// and leaves every field unchanged, except where a method says that it
    /// forgets on purpose.
    /// </summary>
    internal sealed class PlayerPresentationArbiter
    {
        /// <summary>
        /// The native tool animation state. It is restated here because this
        /// file cannot name the game's enum; it matters only for the animator
        /// value a tool pose is expected to show.
        /// </summary>
        internal const int ToolAnimationState = 1;

        /// <summary>A tool pose shows animator value <c>100 + item</c>.</summary>
        internal const int ToolGlobalStateBase = 100;

        /// <summary>
        /// Animator values below this are animator-only presentations (prayer
        /// and the like) that no ordered action carries. Minus one is the
        /// ordinary walking state and is not one of them.
        /// </summary>
        internal const int FirstOrdinaryGlobalState = -1;

        private bool bound;
        private ulong boundLobby, boundHost, boundEpoch, boundActor, boundNonce;
        private object boundLifetime, boundCharacter;

        private bool hasAction;
        private uint sequence, actionSequence;
        private int animationState, itemType;
        private bool moving;

        private bool fishingHeld, formationHeld;
        private PoseStamp fishingStamp, formationStamp;

        private bool applied, applying;
        private int application = 1;
        private bool hasAnimatorGlobal;
        private int animatorGlobal;

        /// <summary>True while a sender incarnation is bound to this avatar.</summary>
        internal bool IsBound => bound;

        /// <summary>True once an ordered action was observed in the current binding.</summary>
        internal bool HasAction => hasAction;

        /// <summary>Newest observed movement packet sequence, or zero.</summary>
        internal uint Sequence => sequence;

        /// <summary>Packet sequence at which the current action began, or zero.</summary>
        internal uint ActionSequence => actionSequence;

        /// <summary>Animation state of the current action; meaningful only while <see cref="HasAction"/>.</summary>
        internal int AnimationState => animationState;

        /// <summary>Item of the current action; meaningful only while <see cref="HasAction"/>.</summary>
        internal int ItemType => itemType;

        /// <summary>Whether the newest observed sample was moving.</summary>
        internal bool IsMoving => moving;

        /// <summary>True while an animator-only state is attached to the current action.</summary>
        internal bool HasAnimatorGlobal => hasAnimatorGlobal;

        /// <summary>The attached animator-only state; meaningful only while <see cref="HasAnimatorGlobal"/>.</summary>
        internal int AnimatorGlobal => animatorGlobal;

        /// <summary>True once the current action reached the native pose and nothing invalidated it since.</summary>
        internal bool IsGenericApplied => applied;

        /// <summary>
        /// The lane that decides the pose now. Formation is reported before
        /// fishing only because one answer is needed; either one suspends the
        /// generic stream in the same way.
        /// </summary>
        internal PresentationOwner Owner
        {
            get
            {
                if (!bound) return PresentationOwner.None;
                if (formationHeld) return PresentationOwner.Formation;
                if (fishingHeld) return PresentationOwner.Fishing;
                return hasAction ? PresentationOwner.Generic : PresentationOwner.None;
            }
        }

        /// <summary>Whether <paramref name="owner"/> currently holds the avatar.</summary>
        internal bool IsHeld(PresentationOwner owner)
        {
            if (!bound) return false;
            if (owner == PresentationOwner.Fishing) return fishingHeld;
            return owner == PresentationOwner.Formation && formationHeld;
        }

        /// <summary>The sender incarnation this arbiter is bound to, or zero when unbound.</summary>
        internal ulong BoundSenderNonce => bound ? boundNonce : 0UL;

        /// <summary>
        /// Admit a stamp built from a frame or a transport as one this arbiter
        /// may order by. The incarnation must equal the bound movement sender
        /// nonce (decision QA2), and the stamp must be known. Anything else,
        /// including a stamp of an unbound arbiter, becomes
        /// <see cref="PoseStamp.Unknown"/>. Unknown is accepted by the claim and
        /// animator-global rules exactly as before stamps existed, so this
        /// never refuses a frame by itself.
        /// </summary>
        internal PoseStamp ConfirmStamp(PoseStamp stamp) =>
            bound && stamp.IsKnown && stamp.SenderNonce == boundNonce ? stamp : PoseStamp.Unknown;

        /// <summary>
        /// The pose <paramref name="owner"/> last held on the avatar: its stamp
        /// while that lane holds it, otherwise <see cref="PoseStamp.Unknown"/>.
        /// A lane that released the avatar has no pose to report.
        /// </summary>
        internal PoseStamp HeldPose(PresentationOwner owner)
        {
            if (!bound) return PoseStamp.Unknown;
            if (owner == PresentationOwner.Fishing) return fishingHeld ? fishingStamp : PoseStamp.Unknown;
            if (owner == PresentationOwner.Formation) return formationHeld ? formationStamp : PoseStamp.Unknown;
            return PoseStamp.Unknown;
        }

        /// <summary>
        /// Name the sender incarnation and avatar this arbiter now serves.
        ///
        /// Everything remembered belongs to one sender incarnation on one
        /// native avatar inside one session and one receiver lifetime. A
        /// reconnect brings a new nonce, a restart on the same avatar a new
        /// nonce or epoch, a replaced world a new character or lifetime; in
        /// each case the old action, its applied marker, its animator-only
        /// state and any held claim describe a presentation that no longer
        /// exists, so a changed binding forgets all of them. An unchanged
        /// binding changes nothing.
        ///
        /// <paramref name="sender"/> is the authenticated peer the sample came
        /// from and <paramref name="actor"/> the actor the sample names. They
        /// must be the same peer: this arbiter never lets one peer's stream
        /// drive another peer's avatar. A missing identity or that mismatch is
        /// refused and changes nothing, so a call nobody could prove can
        /// neither bind the avatar nor erase what its rightful sender built.
        /// A null character is allowed: the avatar may not have one yet, and
        /// the caller applies nothing then.
        /// </summary>
        internal bool Rebind(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch, ulong sender, ulong actor,
            ulong senderNonce, object receiverLifetime, object character)
        {
            if (lobbyId == 0UL || hostSteamId == 0UL || sessionEpoch == 0UL || sender == 0UL || actor == 0UL ||
                sender != actor || senderNonce == 0UL || receiverLifetime == null)
                return false;

            if (bound && boundLobby == lobbyId && boundHost == hostSteamId && boundEpoch == sessionEpoch &&
                boundActor == actor && boundNonce == senderNonce &&
                ReferenceEquals(boundLifetime, receiverLifetime) && ReferenceEquals(boundCharacter, character))
                return true;

            Unbind();
            boundLobby = lobbyId;
            boundHost = hostSteamId;
            boundEpoch = sessionEpoch;
            boundActor = actor;
            boundNonce = senderNonce;
            boundLifetime = receiverLifetime;
            boundCharacter = character;
            bound = true;
            return true;
        }

        /// <summary>
        /// Forget the binding and everything remembered under it. Also drops
        /// the references to the receiver lifetime and the character, so a
        /// retired arbiter keeps neither alive.
        /// </summary>
        internal void Unbind()
        {
            bound = false;
            boundLobby = boundHost = boundEpoch = boundActor = boundNonce = 0UL;
            boundLifetime = boundCharacter = null;
            ForgetStream();
        }

        /// <summary>
        /// Record one sample of the bound sender's ordered action stream.
        ///
        /// The stream only moves forward: a sample older than the newest
        /// observed one, an action identity older than the current one, or a
        /// different pose under the current identity is refused and changes
        /// nothing. The newest sample repeated unchanged is answered as the
        /// same action.
        ///
        /// A new action identity retires what was remembered about the
        /// previous action: its applied marker and its animator-only state.
        /// It also ends every claim whose known stamp was captured before the
        /// new action began, because that bespoke pose is older than the
        /// action replacing it. A claim with an unknown stamp cannot be
        /// ordered and stays until its lane releases it.
        ///
        /// Within one action, a moving sample drops the animator-only state:
        /// such a state is only ever shown on a stationary pose.
        /// </summary>
        internal PresentationObservation ObserveOrderedAction(uint sequence, uint actionSequence,
            int state, int item, bool moving)
        {
            if (!bound || !IsWellFormed(sequence, actionSequence)) return PresentationObservation.Refused;

            bool newAction = !hasAction || actionSequence != this.actionSequence;
            if (hasAction)
            {
                if (sequence < this.sequence || actionSequence < this.actionSequence)
                    return PresentationObservation.Refused;
                if (!newAction && (state != animationState || item != itemType))
                    return PresentationObservation.Refused;
                if (sequence == this.sequence && (newAction || moving != this.moving))
                    return PresentationObservation.Refused;
            }

            if (newAction)
            {
                NextApplication();
                hasAnimatorGlobal = false;
                animatorGlobal = 0;
                if (fishingHeld && fishingStamp.IsKnown && fishingStamp.ActionSequence < actionSequence)
                {
                    fishingHeld = false;
                    fishingStamp = PoseStamp.Unknown;
                }
                if (formationHeld && formationStamp.IsKnown && formationStamp.ActionSequence < actionSequence)
                {
                    formationHeld = false;
                    formationStamp = PoseStamp.Unknown;
                }
            }
            else if (moving && hasAnimatorGlobal)
            {
                hasAnimatorGlobal = false;
                animatorGlobal = 0;
                applied = false;
            }

            hasAction = true;
            this.sequence = sequence;
            this.actionSequence = actionSequence;
            animationState = state;
            itemType = item;
            this.moving = moving;
            return newAction ? PresentationObservation.NewAction : PresentationObservation.SameAction;
        }

        /// <summary>
        /// Record a sample the movement transport has already admitted as the
        /// sender's current one.
        ///
        /// The transport owns the sequence floor and legitimately starts it
        /// again without any change this arbiter can see: a new world
        /// generation numbers the same sender incarnation from one. For a
        /// caller holding that proof, a sample this arbiter would refuse as
        /// old therefore means the floor it remembers belongs to a numbering
        /// the transport has retired. Refusing would leave the avatar frozen
        /// on the old pose until the new numbering passed the old floor, so
        /// the stream is forgotten, as on a rebind, and the sample starts it
        /// again. A sample that is malformed in itself is still refused and
        /// forgets nothing.
        ///
        /// Callers without the transport's proof must use
        /// <see cref="ObserveOrderedAction"/>.
        /// </summary>
        internal PresentationObservation ObserveAdmittedAction(uint sequence, uint actionSequence,
            int state, int item, bool moving)
        {
            PresentationObservation observed = ObserveOrderedAction(sequence, actionSequence, state, item, moving);
            if (observed != PresentationObservation.Refused || !bound || !IsWellFormed(sequence, actionSequence))
                return observed;

            ForgetStream();
            return ObserveOrderedAction(sequence, actionSequence, state, item, moving);
        }

        /// <summary>
        /// Let fishing or formation take the avatar.
        ///
        /// A known stamp must name this lane as its owner and come from the
        /// bound sender incarnation. Its action identity must not be older
        /// than the action currently shown: a bespoke pose captured before that
        /// action began lost to it already. Its pose counter must not be older
        /// than the lane's own held pose, so an older known stamp never
        /// replaces a newer one. An unknown stamp cannot be ordered and is
        /// always accepted, which is how every lane behaves until stamps are
        /// sent on the wire.
        ///
        /// Taking the avatar invalidates the generic applied marker, because
        /// the holder overwrites the native pose; that is what makes the
        /// generic action replay after the release. Repeating a claim is
        /// allowed and keeps it held.
        ///
        /// The accepted stamp always replaces the lane's stored one, so an
        /// unknown re-claim erases a known stamp and the claim then stays
        /// until its lane releases it. A lane that starts delivering stamps
        /// must therefore stop being mirrored by unstamped re-claims, or a
        /// newer action could no longer end its claim.
        /// </summary>
        internal bool TryClaim(PresentationOwner owner, PoseStamp stamp)
        {
            if (!bound || (owner != PresentationOwner.Fishing && owner != PresentationOwner.Formation))
                return false;
            if (!stamp.IsKnown && !stamp.IsUnknown) return false;

            bool fishing = owner == PresentationOwner.Fishing;
            if (stamp.IsKnown)
            {
                if (stamp.OwnerKind != owner || stamp.SenderNonce != boundNonce) return false;
                if (hasAction && stamp.ActionSequence < actionSequence) return false;
                bool held = fishing ? fishingHeld : formationHeld;
                PoseStamp current = fishing ? fishingStamp : formationStamp;
                if (held && current.IsKnown && !PoseStamp.IsPoseNotOlder(current, stamp)) return false;
            }

            if (fishing)
            {
                fishingHeld = true;
                fishingStamp = stamp;
            }
            else
            {
                formationHeld = true;
                formationStamp = stamp;
            }
            applied = false;
            return true;
        }

        /// <summary>
        /// End a lane's hold. The answer is true only when this call ended the
        /// last hold and the newest generic action still has to reach the
        /// native pose, so the caller knows to replay it now. Releasing a lane
        /// that was not holding changes nothing and answers false.
        /// </summary>
        internal bool Release(PresentationOwner owner)
        {
            if (!bound) return false;
            if (owner == PresentationOwner.Fishing && fishingHeld)
            {
                fishingHeld = false;
                fishingStamp = PoseStamp.Unknown;
            }
            else if (owner == PresentationOwner.Formation && formationHeld)
            {
                formationHeld = false;
                formationStamp = PoseStamp.Unknown;
            }
            else return false;

            bool replay;
            return MayApplyGeneric(out replay) && replay;
        }

        /// <summary>
        /// Whether the generic stream decides the pose now. False while the
        /// arbiter is unbound, has no action, or fishing or formation holds
        /// the avatar. <paramref name="replay"/> is true when the newest
        /// action has not reached the native pose yet and is not being
        /// applied right now; it stays true until
        /// <see cref="CompleteGenericApply"/> reports success, so one
        /// successful application answers it exactly once per action.
        /// </summary>
        internal bool MayApplyGeneric(out bool replay)
        {
            replay = false;
            if (!bound || !hasAction || fishingHeld || formationHeld) return false;
            replay = !applied && !applying;
            return true;
        }

        /// <summary>
        /// Start applying the newest action to the native pose. Zero means
        /// there is nothing to apply; any other value is a ticket that must be
        /// handed back to <see cref="CompleteGenericApply"/>.
        ///
        /// The ticket exists because native animation calls can run mod code
        /// again before they return. While an application is open a second
        /// one for the same action is not started, and a ticket taken for an
        /// action that has since been replaced or forgotten no longer closes
        /// anything.
        /// </summary>
        internal int BeginGenericApply()
        {
            bool replay;
            if (!MayApplyGeneric(out replay) || !replay) return 0;
            applying = true;
            return application;
        }

        /// <summary>
        /// Close the application opened by <see cref="BeginGenericApply"/>.
        /// A ticket for a replaced action is ignored. The action is marked
        /// applied only when the caller completed every native step and no
        /// lane took the avatar in the meantime; otherwise it stays pending
        /// and is offered for replay again.
        /// </summary>
        internal void CompleteGenericApply(int ticket, bool completed)
        {
            if (ticket == 0 || ticket != application || !applying) return;
            applying = false;
            if (completed && bound && hasAction && !fishingHeld && !formationHeld) applied = true;
        }

        /// <summary>
        /// Whether an animator value arriving on the unsequenced parity lane
        /// may be shown on the current action.
        ///
        /// That lane cannot change the action or the facing. A value is only
        /// accepted for the exact stationary pose the ordered stream shows
        /// while the generic stream owns the avatar, and it must either be an
        /// animator-only state or the value that pose shows anyway. A known
        /// stamp additionally has to come from the bound sender incarnation
        /// and must not be older than the current action; an unknown stamp is
        /// matched by value alone, as before stamps existed.
        /// </summary>
        internal bool MayApplyAnimatorGlobal(PoseStamp stamp, int state, int item, int globalState)
        {
            if (!bound || !hasAction || fishingHeld || formationHeld) return false;
            if (!stamp.IsKnown && !stamp.IsUnknown) return false;
            if (stamp.IsKnown && (stamp.SenderNonce != boundNonce || stamp.ActionSequence < actionSequence)) return false;
            if (state != animationState || item != itemType || moving) return false;
            int expected = state == ToolAnimationState ? ToolGlobalStateBase + item : state;
            return globalState < FirstOrdinaryGlobalState || globalState == expected;
        }

        /// <summary>
        /// Attach the animator value to the current action, under the same
        /// rule as <see cref="MayApplyAnimatorGlobal"/>, which is evaluated
        /// again here so a refused value can never be recorded. An ordinary
        /// value clears an attached animator-only state. The answer is true
        /// only when the attached state changed; the generic action must then
        /// be applied again so the native animator shows it.
        /// </summary>
        internal bool RecordAnimatorGlobal(PoseStamp stamp, int state, int item, int globalState)
        {
            if (!MayApplyAnimatorGlobal(stamp, state, item, globalState)) return false;
            bool special = globalState < FirstOrdinaryGlobalState;
            if (special == hasAnimatorGlobal && (!special || animatorGlobal == globalState)) return false;
            hasAnimatorGlobal = special;
            animatorGlobal = special ? globalState : 0;
            applied = false;
            return true;
        }

        /// <summary>
        /// Judge one raw visual packet whose entries the visual lane has
        /// written (or is about to write) on this avatar.
        ///
        /// A packet captured under the current action or a later one needs no
        /// more work: what it wrote belongs to the pose now shown. A packet
        /// captured under an older action may have written the sprites of a
        /// tool or attack pose that a newer action already replaced, so its
        /// surviving entries are kept and the current owner's pose is applied
        /// again afterwards.
        ///
        /// An unbound arbiter, one with no action yet, and an unknown stamp
        /// have no order to judge by and answer
        /// <see cref="RawVisualVerdict.Apply"/>, as before stamps existed. A
        /// known stamp from another sender incarnation is read as unknown, as
        /// <see cref="ConfirmStamp"/> does. A stamp that is neither known nor
        /// unknown is refused. This call changes nothing.
        /// </summary>
        internal RawVisualVerdict JudgeRawVisual(PoseStamp stamp)
        {
            if (!bound || !hasAction) return RawVisualVerdict.Apply;
            if (stamp.IsUnknown) return RawVisualVerdict.Apply;
            if (!stamp.IsKnown) return RawVisualVerdict.Refused;
            if (stamp.SenderNonce != boundNonce) return RawVisualVerdict.Apply;
            return stamp.ActionSequence >= actionSequence
                ? RawVisualVerdict.Apply
                : RawVisualVerdict.ApplyThenReassert;
        }

        /// <summary>
        /// Record that something outside the generic stream wrote the native
        /// pose of this avatar, so the current generic action no longer shows
        /// and must be applied again. The answer of
        /// <see cref="MayApplyGeneric"/> then offers one replay, which
        /// <see cref="CompleteGenericApply"/> consumes.
        ///
        /// Nothing changes while the arbiter is unbound or has no action,
        /// because there is no action to show, and nothing changes while an
        /// application is open: that application finishes the pose and marks
        /// it applied itself. While fishing or formation holds the avatar the
        /// marker is already clear, and the replay stays suppressed until the
        /// last holder lets go.
        /// </summary>
        internal void MarkGenericDisturbed()
        {
            if (bound && hasAction && !applying) applied = false;
        }

        private static bool IsWellFormed(uint sequence, uint actionSequence) =>
            sequence != 0U && actionSequence != 0U && actionSequence <= sequence;

        private void ForgetStream()
        {
            hasAction = false;
            sequence = actionSequence = 0U;
            animationState = itemType = 0;
            moving = false;
            fishingHeld = formationHeld = false;
            fishingStamp = formationStamp = PoseStamp.Unknown;
            hasAnimatorGlobal = false;
            animatorGlobal = 0;
            NextApplication();
        }

        // A new ticket value makes every ticket handed out before it stale.
        // Zero is skipped because it is the "nothing to apply" answer.
        private void NextApplication()
        {
            applied = false;
            applying = false;
            unchecked { application++; }
            if (application == 0) application = 1;
        }
    }
}
