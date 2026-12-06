using System;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum NativeBootstrapEnrollmentReceiveResult
    {
        Routed,
        Malformed,
        NoSession,
        SessionMismatch,
        KindNotAcceptedByRole,
        SenderRoleMismatch,
        NotExpected,
        DecodeFailed
    }

    /// <summary>
    /// Plain session and lobby facts for one opcode-127 receive. The Steam
    /// boundary captures them from its exact world-entry session and lobby.
    /// </summary>
    internal sealed class NativeBootstrapEnrollmentReceiveContext
    {
        internal NativeBootstrapEnrollmentReceiveContext(bool inLobby,
            bool localIsHost, bool localIsClient, ulong sessionLobbyId,
            ulong sessionHostSteamId, ulong sessionEpoch, ulong localActorSteamId,
            Func<ulong, bool> isCurrentLobbyMember,
            Func<ulong, bool> isPeerCompatibilityValidated,
            Func<ulong, bool> isExactCurrentLobbyOwner,
            Func<bool> isCurrentSession = null)
        {
            InLobby = inLobby;
            LocalIsHost = localIsHost;
            LocalIsClient = localIsClient;
            SessionLobbyId = sessionLobbyId;
            SessionHostSteamId = sessionHostSteamId;
            SessionEpoch = sessionEpoch;
            LocalActorSteamId = localActorSteamId;
            IsCurrentLobbyMember = isCurrentLobbyMember;
            IsPeerCompatibilityValidated = isPeerCompatibilityValidated;
            IsExactCurrentLobbyOwner = isExactCurrentLobbyOwner;
            IsCurrentSession = isCurrentSession;
        }

        internal bool InLobby { get; }
        internal bool LocalIsHost { get; }
        internal bool LocalIsClient { get; }
        internal ulong SessionLobbyId { get; }
        internal ulong SessionHostSteamId { get; }
        internal ulong SessionEpoch { get; }
        internal ulong LocalActorSteamId { get; }
        internal Func<ulong, bool> IsCurrentLobbyMember { get; }
        internal Func<ulong, bool> IsPeerCompatibilityValidated { get; }
        internal Func<ulong, bool> IsExactCurrentLobbyOwner { get; }
        internal Func<bool> IsCurrentSession { get; }
    }

    /// <summary>
    /// Strict opcode-127 receive order. Cheap checks run first: the fixed
    /// header and the exact length its kind implies, the session tuple, the
    /// kinds the local role accepts, the sender's lobby role, and whether an
    /// active enrollment expects this kind from this sender. Only then is the
    /// frame fully decoded, which copies a profile body and hashes it. A
    /// routed frame is still untrusted; the coordinator compares the complete
    /// attempt tuple and enrollment identity before acting. A frame refused as
    /// malformed or undecodable is charged to the budget of the enrollment its
    /// sender can be speaking for (see Undecodable below).
    /// </summary>
    internal static class NativeBootstrapEnrollmentReceiveGate
    {
        internal static NativeBootstrapEnrollmentReceiveResult TryAdmit(ulong sender,
            byte[] data, int length, NativeBootstrapEnrollmentReceiveContext context,
            out NativeBootstrapEnrollmentCodec.Frame frame) =>
            TryAdmitCore(sender, data, length, context, requireExpectation: true,
                out frame);

        /// <summary>
        /// Client side, before any newcomer enrollment exists. Admits only a
        /// NewcomerPrepare from the exact lobby owner that hosts this session,
        /// addressed to this installation, with the session tuple, and decodes
        /// it so the caller can create the newcomer entrant from the frame's
        /// exact attempt. Every check of <see cref="TryAdmit"/> runs except the
        /// active-enrollment expectation, which cannot exist yet. The caller
        /// still creates at most one entrant, and the coordinator then compares
        /// the complete attempt tuple of every later frame.
        /// </summary>
        internal static NativeBootstrapEnrollmentReceiveResult TryAdmitNewcomerPrepareWithoutEntrant(
            ulong sender, byte[] data, int length,
            NativeBootstrapEnrollmentReceiveContext context,
            out NativeBootstrapEnrollmentCodec.Frame frame)
        {
            frame = null;
            if (!NativeBootstrapEnrollmentCodec.TryPeekHeader(data, length,
                    out NativeBootstrapEnrollmentKind kind, out _, out _, out _, out _,
                    out _, out _))
                return NativeBootstrapEnrollmentReceiveResult.Malformed;
            if (context == null) return NativeBootstrapEnrollmentReceiveResult.NoSession;
            if (context.LocalIsHost || kind != NativeBootstrapEnrollmentKind.NewcomerPrepare)
                return NativeBootstrapEnrollmentReceiveResult.KindNotAcceptedByRole;
            return TryAdmitCore(sender, data, length, context, requireExpectation: false,
                out frame);
        }

        private static NativeBootstrapEnrollmentReceiveResult TryAdmitCore(ulong sender,
            byte[] data, int length, NativeBootstrapEnrollmentReceiveContext context,
            bool requireExpectation, out NativeBootstrapEnrollmentCodec.Frame frame)
        {
            frame = null;
            NativeBootstrapEnrollmentCoordinator.UndecodableFrameTarget accountingTarget =
                CaptureUndecodableFrameTarget(sender, context);
            if (!NativeBootstrapEnrollmentCodec.TryPeekHeader(data, length,
                    out NativeBootstrapEnrollmentKind kind, out Guid requestId,
                    out ulong lobbyId, out ulong hostSteamId, out ulong sessionEpoch,
                    out ulong entrantSteamId, out _))
                return Undecodable(sender, context, accountingTarget,
                    NativeBootstrapEnrollmentReceiveResult.Malformed);

            if (!HasSession(sender, context))
                return NativeBootstrapEnrollmentReceiveResult.NoSession;

            if (lobbyId != context.SessionLobbyId ||
                hostSteamId != context.SessionHostSteamId ||
                sessionEpoch != context.SessionEpoch)
                return NativeBootstrapEnrollmentReceiveResult.SessionMismatch;

            // Newcomer kinds travel in the same directions as their bootstrap
            // shapes; the coordinator matches each to its enrollment's purpose.
            NativeBootstrapEnrollmentKind shape = NativeBootstrapEnrollmentCodec.ShapeOf(kind);
            if (context.LocalIsHost)
            {
                if (shape != NativeBootstrapEnrollmentKind.Profile &&
                    shape != NativeBootstrapEnrollmentKind.Refusal &&
                    kind != NativeBootstrapEnrollmentKind.NewcomerClaim)
                    return NativeBootstrapEnrollmentReceiveResult.KindNotAcceptedByRole;
                // Toward the host: a validated non-host member speaking only
                // for itself.
                if (sender == context.SessionHostSteamId || sender != entrantSteamId ||
                    !Holds(context.IsCurrentLobbyMember, sender) ||
                    !Holds(context.IsPeerCompatibilityValidated, sender))
                    return NativeBootstrapEnrollmentReceiveResult.SenderRoleMismatch;
            }
            else
            {
                if (shape == NativeBootstrapEnrollmentKind.Profile ||
                    kind == NativeBootstrapEnrollmentKind.NewcomerClaim)
                    return NativeBootstrapEnrollmentReceiveResult.KindNotAcceptedByRole;
                // Toward an entrant: the exact lobby owner that hosts this
                // session, addressing this installation.
                if (sender != context.SessionHostSteamId ||
                    !Holds(context.IsExactCurrentLobbyOwner, sender) ||
                    entrantSteamId != context.LocalActorSteamId)
                    return NativeBootstrapEnrollmentReceiveResult.SenderRoleMismatch;
            }

            if (requireExpectation &&
                !NativeBootstrapEnrollmentCoordinator.IsExpectedFrame(context.LocalIsHost,
                    sender, kind, entrantSteamId, requestId))
                return NativeBootstrapEnrollmentReceiveResult.NotExpected;

            if (!NativeBootstrapEnrollmentCodec.TryDecode(data, length,
                    out NativeBootstrapEnrollmentCodec.Frame decoded, out _) ||
                decoded == null || decoded.Kind != kind || decoded.RequestId != requestId ||
                decoded.LobbyId != lobbyId ||
                decoded.HostSteamId != hostSteamId || decoded.SessionEpoch != sessionEpoch ||
                decoded.EntrantSteamId != entrantSteamId)
                return Undecodable(sender, context, accountingTarget,
                    NativeBootstrapEnrollmentReceiveResult.DecodeFailed, roleAlreadyValidated: true);
            frame = decoded;
            return NativeBootstrapEnrollmentReceiveResult.Routed;
        }

        private static bool HasSession(ulong sender,
            NativeBootstrapEnrollmentReceiveContext context) =>
            context != null && context.InLobby && sender != 0UL &&
            context.LocalIsHost != context.LocalIsClient &&
            context.SessionLobbyId != 0UL && context.SessionHostSteamId != 0UL &&
            context.SessionEpoch != 0UL && context.LocalActorSteamId != 0UL &&
            context.LocalIsHost == (context.LocalActorSteamId == context.SessionHostSteamId);

        /// <summary>
        /// A frame refused as malformed or undecodable spends the budget of
        /// the active enrollment its sender can be speaking for. Only a sender
        /// in the role this side accepts frames from is charged: toward the
        /// host, a validated non-host lobby member; toward an entrant, the
        /// exact lobby owner that hosts the session. The coordinator decides
        /// whether an active, unpublished enrollment exchanges with that
        /// sender; every other refusal here costs nothing to decode and stays
        /// free.
        /// </summary>
        private static NativeBootstrapEnrollmentReceiveResult Undecodable(ulong sender,
            NativeBootstrapEnrollmentReceiveContext context,
            NativeBootstrapEnrollmentCoordinator.UndecodableFrameTarget accountingTarget,
            NativeBootstrapEnrollmentReceiveResult result, bool roleAlreadyValidated = false)
        {
            bool eligible = accountingTarget != null && HasSession(sender, context);
            if (eligible && !roleAlreadyValidated)
                eligible = context.LocalIsHost
                    ? sender != context.SessionHostSteamId &&
                        Holds(context.IsCurrentLobbyMember, sender) &&
                        Holds(context.IsPeerCompatibilityValidated, sender)
                    : sender == context.SessionHostSteamId &&
                        Holds(context.IsExactCurrentLobbyOwner, sender);
            // The predicates above can synchronously replace the lobby or its enrollment.
            // Charge only the exact enrollment captured before any callback ran, and let
            // the coordinator recheck this exact session under its accounting lock.
            if (eligible)
                NativeBootstrapEnrollmentCoordinator.TrySpendUndecodableFrame(
                    accountingTarget,
                    result == NativeBootstrapEnrollmentReceiveResult.Malformed
                        ? NativeBootstrapEnrollmentCoordinator.UndecodableFrameKind.MalformedHeader
                        : NativeBootstrapEnrollmentCoordinator.UndecodableFrameKind.FailedDecode,
                    context.IsCurrentSession);
            return result;
        }

        private static NativeBootstrapEnrollmentCoordinator.UndecodableFrameTarget
            CaptureUndecodableFrameTarget(ulong sender,
                NativeBootstrapEnrollmentReceiveContext context)
        {
            if (!HasSession(sender, context)) return null;
            return NativeBootstrapEnrollmentCoordinator.TryCaptureUndecodableFrameTarget(
                context.LocalIsHost, sender, context.SessionLobbyId, context.SessionHostSteamId,
                context.SessionEpoch, context.LocalActorSteamId, out var target) ? target : null;
        }

        private static bool Holds(Func<ulong, bool> predicate, ulong steamId)
        {
            try { return predicate != null && predicate(steamId); }
            catch (Exception) { return false; }
        }
    }
}
