using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Captures the typed-campaign binding of one mixed-stat operation from the
    /// exact accepted session. The enrollment is reached only through the
    /// transport and session the operation already runs under
    /// (<see cref="ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding"/>);
    /// there is no accessor that returns "the" current head without a session.
    /// </summary>
    internal static class MixedStatOperationBindings
    {
        /// <summary>
        /// Captures the binding for an operation whose target bag belongs to
        /// <paramref name="ownerSteamId"/>.
        /// <para>
        /// <see cref="MixedStatBindingStatus.Untyped"/>: no accepted session, or no
        /// enrollment bound to it. The returned binding is inert and the path keeps
        /// today's behaviour. <see cref="MixedStatBindingStatus.Refused"/>: an
        /// enrollment is bound to the session but the actor, session or head could
        /// not be authenticated; no binding is returned and the caller must refuse
        /// before it mutates anything.
        /// </para>
        /// <para>
        /// <paramref name="requesterSteamId"/> names the authenticated actor that
        /// caused the operation, or zero when the owner did. On a host session it
        /// must be another member; on a client session it must be the host. The
        /// callers prove that actor's admission; this capture only fixes who it is.
        /// </para>
        /// <para>
        /// <paramref name="duringInstall"/> is for the character install (the
        /// pre-spawn staging and the post-spawn activation). That install creates
        /// the successor of an enrollment whose world was replaced, so a registration
        /// whose lifetime has already ended is not a typed campaign for it. Every
        /// steady-state operation leaves it false and refuses on such a registration.
        /// </para>
        /// The head read may cross storage callbacks, so the accepted session is
        /// compared again after it.
        /// </summary>
        internal static MixedStatBindingStatus TryCapture(
            MixedStatOperationKind kind,
            ulong operationKey,
            ulong ownerSteamId,
            object target,
            Func<bool> ownerPassive,
            ulong requesterSteamId,
            Func<bool> requesterPassive,
            ActorOperationSessionBinding expectedSession,
            out MixedStatOperationBinding binding,
            out string error,
            bool duringInstall = false)
        {
            binding = null;
            error = string.Empty;

            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session = null;
            if (transport == null ||
                !transport.TryGetStateReceiverSession(out session) ||
                session == null)
            {
                // Without an accepted session no enrollment can be bound to one.
                // A caller that already required the session keeps that refusal.
                binding = MixedStatOperationBinding.CreateUntyped(kind, operationKey);
                return MixedStatBindingStatus.Untyped;
            }
            if (expectedSession != null && !ReferenceEquals(session, expectedSession))
            {
                error = "the accepted session is not the session the operation was admitted under";
                return MixedStatBindingStatus.Refused;
            }

            CampaignOperationBindingStatus status =
                ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(
                    transport, session, duringInstall, out CampaignOperationBinding campaign);

            if (status == CampaignOperationBindingStatus.NoTypedCampaign)
            {
                SteamP2PManager probeTransport = transport;
                ActorOperationSessionBinding probeSession = session;
                bool probeDuringInstall = duringInstall;
                binding = MixedStatOperationBinding.CreateUntyped(kind, operationKey,
                    () => ProbeEnrollment(probeTransport, probeSession,
                        probeDuringInstall));
                return MixedStatBindingStatus.Untyped;
            }
            if (status != CampaignOperationBindingStatus.Bound || campaign == null)
            {
                error = "the campaign head could not be authenticated for this session";
                return MixedStatBindingStatus.Refused;
            }

            ulong requester = requesterSteamId == 0UL ? ownerSteamId : requesterSteamId;
            if (ownerSteamId == 0UL || session.LocalActorSteamId == 0UL ||
                session.HostSteamId == 0UL)
            {
                error = "the session or the owning character is not identified";
                return MixedStatBindingStatus.Refused;
            }
            if (requesterSteamId == 0UL)
            {
                // A local action: the owner must be this session's own actor.
                if (ownerSteamId != session.LocalActorSteamId)
                {
                    error = "the owning character is not the session's local actor";
                    return MixedStatBindingStatus.Refused;
                }
            }
            else if (session.Role == ActorOperationSessionRole.Host)
            {
                // A member's request served by the host: the target is the host's
                // own character and the requester is a different member.
                if (ownerSteamId != session.LocalActorSteamId ||
                    ownerSteamId != session.HostSteamId ||
                    requesterSteamId == session.HostSteamId)
                {
                    error = "the request was not served for the host's own character by another member";
                    return MixedStatBindingStatus.Refused;
                }
            }
            else if (session.Role == ActorOperationSessionRole.Client)
            {
                // A projection installed on this client: the requester is the host.
                if (ownerSteamId != session.LocalActorSteamId ||
                    requesterSteamId != session.HostSteamId)
                {
                    error = "the projection did not come from the host for this client's own character";
                    return MixedStatBindingStatus.Refused;
                }
            }
            else
            {
                error = "the session role is not admitted";
                return MixedStatBindingStatus.Refused;
            }

            SteamP2PManager boundTransport = transport;
            ActorOperationSessionBinding boundSession = session;
            string bindError = string.Empty;
            if (!transport.IsStateReceiverSessionBound(session) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport))
            {
                error = "the accepted session changed while the head was read";
                return MixedStatBindingStatus.Refused;
            }
            if (!MixedStatOperationBinding.TryBind(kind, operationKey, ownerSteamId,
                    requester, session, campaign, target, ownerPassive,
                    requesterPassive,
                    () => ReferenceEquals(SteamP2PManager.Instance, boundTransport) &&
                        boundTransport.IsStateReceiverSessionBound(boundSession),
                    out binding, out bindError))
            {
                binding = null;
                error = string.IsNullOrEmpty(bindError)
                    ? "the typed campaign binding could not be built"
                    : bindError;
                return MixedStatBindingStatus.Refused;
            }
            return MixedStatBindingStatus.Bound;
        }

        /// <summary>
        /// True when a typed-campaign enrollment is bound to this exact accepted
        /// session. It is how a requesting player's own client decides whether a
        /// host refusal is reported; it reads no head and mutates nothing.
        /// </summary>
        internal static bool IsTypedSession(ActorOperationSessionBinding session)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            return session != null && transport != null &&
                transport.IsStateReceiverSessionBound(session) &&
                ProbeEnrollment(transport, session, duringInstall: false) !=
                    MixedStatBindingStatus.Untyped;
        }

        // Cheap by construction: an unbound session returns before any head read.
        private static MixedStatBindingStatus ProbeEnrollment(
            SteamP2PManager transport,
            ActorOperationSessionBinding session,
            bool duringInstall)
        {
            if (!ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !transport.IsStateReceiverSessionBound(session))
                return MixedStatBindingStatus.Untyped;
            CampaignOperationBindingStatus status =
                ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(
                    transport, session, duringInstall, out _);
            return status == CampaignOperationBindingStatus.NoTypedCampaign
                ? MixedStatBindingStatus.Untyped
                : status == CampaignOperationBindingStatus.Bound
                    ? MixedStatBindingStatus.Bound
                    : MixedStatBindingStatus.Refused;
        }
    }
}
