using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The three production paths that compose a mixed player-GameRes scalar from
    /// campaign state, one Steam-ID owner's residual and a local buff overlay.
    /// </summary>
    internal enum MixedStatOperationKind : byte
    {
        /// <summary>
        /// The connected npc_inquisitor body_max increment, applied on the host.
        /// </summary>
        InquisitorBodyIncrement = 1,

        /// <summary>
        /// The authenticated host's campaign body-capacity projection, installed
        /// on a client's own character.
        /// </summary>
        CampaignBodyProjection = 2,

        /// <summary>
        /// The exact campaign / owner-residual / buff decomposition check that
        /// stages, activates or captures one character's residual record.
        /// </summary>
        OwnerResidualCapture = 3
    }

    /// <summary>
    /// Whether the exact accepted session of a mixed-stat operation has an active
    /// typed-campaign enrollment.
    /// </summary>
    internal enum MixedStatBindingStatus : byte
    {
        /// <summary>
        /// No typed campaign is bound to the accepted session. The operation keeps
        /// its existing validation and the binding does not add a refusal.
        /// </summary>
        Untyped = 0,

        /// <summary>
        /// A typed enrollment is bound to this exact session and the binding
        /// carries the head authenticated through it.
        /// </summary>
        Bound = 1,

        /// <summary>
        /// A typed enrollment is bound but the actor, session or head could not
        /// be authenticated. The operation must refuse and mutate nothing; it
        /// never falls back to the untyped route.
        /// </summary>
        Refused = 2
    }

    /// <summary>
    /// The authenticated typed-campaign evidence of one mixed-stat operation:
    /// the exact operation incarnation, the character that owns the target bag,
    /// the authenticated requester, the accepted application session, the
    /// campaign head and enrollment read through that session, and the exact
    /// native target.
    /// <para>
    /// A mixed scalar is campaign base plus owner residual plus buff overlay, so
    /// writing it changes shared campaign state and one character's personal
    /// state together. The binding is how a path proves, before it writes, that
    /// the actor, session, head and target it prepared against are still the
    /// ones in force. It is built only by <see cref="MixedStatOperationBindings"/>
    /// from the enrollment's session-keyed capture, so there is no global head
    /// accessor and no way to build a typed binding from a bare head.
    /// </para>
    /// <para>
    /// It is admission evidence, not mutation authority. A path checks
    /// <see cref="TryRecheckActive"/> where it already runs its callback-capable
    /// readers and <see cref="IsPassiveCurrent"/> inside every callback-free
    /// terminal pin, immediately before its native write and again before it
    /// publishes the result. An untyped binding adds no refusal of its own
    /// except when an enrollment appears for the session mid-operation.
    /// </para>
    /// </summary>
    internal sealed class MixedStatOperationBinding
    {
        private static readonly object Gate = new object();
        private static readonly object[] LatestOperation = new object[4];

        private readonly Func<bool> ownerPassive;
        private readonly Func<bool> requesterPassive;
        private readonly Func<bool> sessionBound;
        private readonly Func<MixedStatBindingStatus> probeEnrollment;

        private MixedStatOperationBinding(
            MixedStatOperationKind kind,
            ulong operationKey,
            ulong ownerSteamId,
            ulong requesterSteamId,
            ActorOperationSessionBinding session,
            CampaignOperationBinding campaign,
            object target,
            Func<bool> ownerPassive,
            Func<bool> requesterPassive,
            Func<bool> sessionBound,
            Func<MixedStatBindingStatus> probeEnrollment)
        {
            Kind = kind;
            Operation = new object();
            OperationKey = operationKey;
            TargetSteamId = ownerSteamId;
            RequesterSteamId = requesterSteamId;
            Session = session;
            Campaign = campaign;
            Target = target;
            this.ownerPassive = ownerPassive;
            this.requesterPassive = requesterPassive;
            this.sessionBound = sessionBound;
            this.probeEnrollment = probeEnrollment;
        }

        internal MixedStatOperationKind Kind { get; }

        /// <summary>
        /// The exact operation incarnation. A later binding of the same kind
        /// supersedes it, so a nested or replayed operation can never complete
        /// under an earlier operation's evidence.
        /// </summary>
        internal object Operation { get; }

        /// <summary>The nonce, sequence or occurrence the operation was admitted for.</summary>
        internal ulong OperationKey { get; }

        /// <summary>The Steam-ID character whose bag is the target (the "owner" of the mixed scalar).</summary>
        internal ulong TargetSteamId { get; }

        /// <summary>
        /// The authenticated actor that caused the operation. It equals the owner
        /// for a local action, the member for a request served by the host, and the
        /// host for a projection installed on a client.
        /// </summary>
        internal ulong RequesterSteamId { get; }

        /// <summary>The accepted application session; null only when untyped.</summary>
        internal ActorOperationSessionBinding Session { get; }

        /// <summary>The enrollment and head read through the session; null when untyped.</summary>
        internal CampaignOperationBinding Campaign { get; }

        /// <summary>The exact native target (the owner's GameRes bag or save).</summary>
        internal object Target { get; }

        internal bool IsTyped => Campaign != null;

        /// <summary>
        /// A binding for a session that has no typed campaign. It adds no check to
        /// the path, except that an enrollment appearing for the session during the
        /// operation is refused by <see cref="TryRecheckActive"/>.
        /// </summary>
        internal static MixedStatOperationBinding CreateUntyped(
            MixedStatOperationKind kind,
            ulong operationKey = 0UL,
            Func<MixedStatBindingStatus> probeEnrollment = null)
        {
            return new MixedStatOperationBinding(kind, operationKey, 0UL, 0UL,
                null, null, null, null, null, null, probeEnrollment);
        }

        /// <summary>
        /// Builds a typed binding. The caller proves the actors and session; this
        /// type proves they are still the ones captured. Returns false for an
        /// incomplete or inconsistent capture.
        /// </summary>
        internal static bool TryBind(
            MixedStatOperationKind kind,
            ulong operationKey,
            ulong ownerSteamId,
            ulong requesterSteamId,
            ActorOperationSessionBinding session,
            CampaignOperationBinding campaign,
            object target,
            Func<bool> ownerPassive,
            Func<bool> requesterPassive,
            Func<bool> sessionBound,
            out MixedStatOperationBinding binding,
            out string error)
        {
            binding = null;
            error = "the mixed-stat operation binding is incomplete";
            if (kind < MixedStatOperationKind.InquisitorBodyIncrement ||
                kind > MixedStatOperationKind.OwnerResidualCapture ||
                ownerSteamId == 0UL || requesterSteamId == 0UL ||
                session == null || campaign == null || target == null ||
                sessionBound == null)
                return false;
            if (session.LobbyId == 0UL || session.HostSteamId == 0UL ||
                session.LocalActorSteamId == 0UL)
            {
                error = "the accepted session is incomplete";
                return false;
            }

            var candidate = new MixedStatOperationBinding(kind, operationKey,
                ownerSteamId, requesterSteamId, session, campaign, target,
                ownerPassive, requesterPassive, sessionBound, null);
            object previous;
            lock (Gate)
            {
                previous = LatestOperation[(int)kind];
                LatestOperation[(int)kind] = candidate.Operation;
            }
            if (!candidate.IsPassiveCurrent())
            {
                // A capture that fails must not supersede an operation of the same
                // kind that is still in progress.
                lock (Gate)
                {
                    if (ReferenceEquals(LatestOperation[(int)kind], candidate.Operation))
                        LatestOperation[(int)kind] = previous;
                }
                error = "the typed campaign binding was not current when it was captured";
                return false;
            }

            binding = candidate;
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// True when this binding was captured for the same kind of operation and,
        /// when typed, for the same owner and the same exact native target.
        /// </summary>
        internal bool Covers(
            MixedStatOperationKind kind,
            ulong ownerSteamId,
            object target)
        {
            if (Kind != kind) return false;
            return !IsTyped ||
                (TargetSteamId == ownerSteamId && ownerSteamId != 0UL &&
                 target != null && ReferenceEquals(Target, target));
        }

        /// <summary>
        /// Callback-free. The operation is still the latest of its kind, the owner
        /// and requester are still admitted, the transport still holds the exact
        /// accepted session and the enrollment is still the registered one. It
        /// performs no head read and no Steam or native query. Any throw is false.
        /// Untyped bindings are always current.
        /// </summary>
        internal bool IsPassiveCurrent()
        {
            if (!IsTyped) return true;
            try
            {
                return IsOperationCurrent() &&
                    (ownerPassive == null || ownerPassive()) &&
                    (requesterPassive == null || requesterPassive()) &&
                    sessionBound() &&
                    Campaign.IsPassiveCurrent() &&
                    IsOperationCurrent();
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Callback-capable. Reads the head again through the enrollment and
        /// requires the admitted instance, then closes with the passive check. An
        /// untyped binding instead requires that no enrollment has appeared for the
        /// session. Never throws. Call it where the path already runs its active
        /// readers, before the final passive pin, never between that pin and a
        /// native write.
        /// </summary>
        internal bool TryRecheckActive(out string error)
        {
            error = string.Empty;
            try
            {
                if (!IsTyped)
                {
                    if (probeEnrollment != null &&
                        probeEnrollment() != MixedStatBindingStatus.Untyped)
                    {
                        error = "a typed campaign appeared for this session during the " +
                            "operation";
                        return false;
                    }
                    return true;
                }

                if (!IsPassiveCurrent())
                {
                    error = DescribePassiveFailure();
                    return false;
                }

                CampaignRevisionReference head = Campaign.ReadCurrentHead();
                if (head == null)
                {
                    error = "the campaign head could not be read through the enrollment";
                    return false;
                }
                if (!ReferenceEquals(head, Campaign.AdmittedHead))
                {
                    error = "the campaign head advanced during the operation";
                    return false;
                }
                if (!IsPassiveCurrent())
                {
                    error = DescribePassiveFailure();
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                error = "the typed campaign binding could not be rechecked";
                return false;
            }
        }

        private string DescribePassiveFailure()
        {
            try
            {
                if (!IsOperationCurrent())
                    return "a newer mixed-stat operation of the same kind superseded this one";
                if (ownerPassive != null && !ownerPassive())
                    return "the owning character changed during the operation";
                if (requesterPassive != null && !requesterPassive())
                    return "the requesting actor changed during the operation";
                if (!sessionBound())
                    return "the accepted session was replaced during the operation";
                if (!Campaign.IsPassiveCurrent())
                    return "the campaign enrollment changed during the operation";
            }
            catch (Exception)
            {
            }
            return "the typed campaign binding is no longer current";
        }

        private bool IsOperationCurrent()
        {
            lock (Gate)
                return ReferenceEquals(LatestOperation[(int)Kind], Operation);
        }
    }
}
