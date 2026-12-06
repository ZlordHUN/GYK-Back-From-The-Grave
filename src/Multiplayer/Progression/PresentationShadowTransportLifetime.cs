using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The exact application session and world in which one shadow
    /// presentation was opened. The namespace is compared by identity and the
    /// generation distinguishes world replacements inside the same session.
    /// </summary>
    public readonly struct PresentationShadowTransportContext
    {
        public readonly object SessionIdentity;
        public readonly ulong SessionEpoch;
        public readonly object WorldNamespace;
        public readonly ulong WorldGeneration;
        public readonly ulong LocalActorSteamId;

        public PresentationShadowTransportContext(
            object sessionIdentity,
            ulong sessionEpoch,
            object worldNamespace,
            ulong worldGeneration,
            ulong localActorSteamId)
        {
            SessionIdentity = sessionIdentity;
            SessionEpoch = sessionEpoch;
            WorldNamespace = worldNamespace;
            WorldGeneration = worldGeneration;
            LocalActorSteamId = localActorSteamId;
        }

        public bool IsValid
        {
            get
            {
                return SessionIdentity != null && SessionEpoch != 0UL &&
                       WorldNamespace != null && WorldGeneration != 0UL &&
                       LocalActorSteamId != 0UL;
            }
        }

        public bool NamesSameLifetime(PresentationShadowTransportContext other)
        {
            return IsValid && other.IsValid &&
                   ReferenceEquals(SessionIdentity, other.SessionIdentity) &&
                   SessionEpoch == other.SessionEpoch &&
                   ReferenceEquals(WorldNamespace, other.WorldNamespace) &&
                   WorldGeneration == other.WorldGeneration &&
                   LocalActorSteamId == other.LocalActorSteamId;
        }

        public bool NamesSameSession(PresentationShadowTransportContext other)
        {
            return SessionIdentity != null && other.SessionIdentity != null &&
                   ReferenceEquals(SessionIdentity, other.SessionIdentity) &&
                   SessionEpoch != 0UL && SessionEpoch == other.SessionEpoch;
        }
    }

    public delegate PresentationShadowTransportContext PresentationShadowContextReader();
    public delegate int PresentationShadowRecipientReader();
    public delegate bool PresentationShadowFrameSender(byte[] frame, Func<bool> isStillCurrent);
    public delegate PresentationShadowEmit PresentationShadowCommandFactory(
        PresentationShadowEmitter emitter, float now, int recipients, out byte[] frame);

    /// <summary>The outcome of one production presentation transport operation.</summary>
    public readonly struct PresentationShadowTransportResult
    {
        public readonly PresentationShadowEmit Emit;
        public readonly PresentationShadowEmission Summary;
        public readonly uint PresentationId;
        public readonly bool Dropped;
        public readonly bool Sent;

        internal PresentationShadowTransportResult(
            PresentationShadowEmit emit,
            PresentationShadowEmission summary,
            uint presentationId,
            bool dropped,
            bool sent)
        {
            Emit = emit;
            Summary = summary;
            PresentationId = presentationId;
            Dropped = dropped;
            Sent = sent;
        }
    }

    /// <summary>
    /// Binds the production shadow emitter to the exact session and active
    /// world where it opened. Every command and end rechecks that binding
    /// after recipient lookup and passes the same check into the transport's
    /// guarded broadcast, which checks again after its own membership lookup
    /// and before each peer send.
    /// </summary>
    public sealed class PresentationShadowTransportLifetime
    {
        private readonly PresentationShadowEmitter emitter = new PresentationShadowEmitter();
        private PresentationShadowTransportContext boundContext;
        private object boundToken;

        public bool IsOpen => emitter.IsOpen;

        public uint PresentationId => emitter.PresentationId;

        public ulong SessionEpoch => emitter.SessionEpoch;

        public bool IsSessionCurrent(
            uint presentationId,
            PresentationShadowTransportContext current)
        {
            return presentationId != 0U && emitter.PresentationId == presentationId &&
                   boundToken != null &&
                   boundContext.NamesSameSession(current);
        }

        public PresentationShadowTransportResult TryBegin(
            string scriptName,
            float x,
            float y,
            float z,
            float now,
            PresentationShadowContextReader readCurrent,
            PresentationShadowRecipientReader readRecipients,
            PresentationShadowFrameSender sendFrame)
        {
            if (emitter.IsOpen || readCurrent == null || readRecipients == null || sendFrame == null)
                return Result(PresentationShadowEmit.None);

            PresentationShadowTransportContext opening = readCurrent();
            if (!opening.IsValid)
                return Result(PresentationShadowEmit.Withheld);

            int recipients = readRecipients();
            if (!opening.NamesSameLifetime(readCurrent()))
                return Result(PresentationShadowEmit.None);

            PresentationShadowEmit emitted = emitter.TryBegin(
                opening.SessionEpoch,
                opening.LocalActorSteamId,
                scriptName,
                x,
                y,
                z,
                now,
                recipients,
                out byte[] frame);
            if (emitted != PresentationShadowEmit.Frame)
                return Result(emitted);

            boundContext = opening;
            uint id = emitter.PresentationId;
            object token = boundToken = new object();
            bool sent = sendFrame(frame, () => IsBoundCurrent(id, token, opening, readCurrent));
            if (!sent)
            {
                if (!opening.NamesSameLifetime(readCurrent()))
                    return Drop(emitted, id, token, opening);

                if (!Owns(id, token, opening))
                    return Result(PresentationShadowEmit.None);

                emitter.NoteUnsent();
            }

            return new PresentationShadowTransportResult(
                emitted,
                default(PresentationShadowEmission),
                Owns(id, token, opening) ? id : 0U,
                false,
                sent);
        }

        public PresentationShadowTransportResult Emit(
            uint presentationId,
            float now,
            PresentationShadowContextReader readCurrent,
            PresentationShadowRecipientReader readRecipients,
            PresentationShadowFrameSender sendFrame,
            PresentationShadowCommandFactory makeCommand)
        {
            if (presentationId == 0U || emitter.PresentationId != presentationId ||
                readCurrent == null || readRecipients == null || sendFrame == null || makeCommand == null)
            {
                return Result(PresentationShadowEmit.None);
            }

            PresentationShadowTransportContext opening = boundContext;
            object token = boundToken;
            if (!opening.NamesSameLifetime(readCurrent()))
                return Drop(PresentationShadowEmit.None, presentationId, token, opening);

            int recipients = readRecipients();
            if (!opening.NamesSameLifetime(readCurrent()))
                return Drop(PresentationShadowEmit.None, presentationId, token, opening);
            if (!Owns(presentationId, token, opening))
                return Result(PresentationShadowEmit.None);

            PresentationShadowEmit emitted = makeCommand(emitter, now, recipients, out byte[] frame);
            if (emitted != PresentationShadowEmit.Frame)
                return Result(emitted);

            bool sent = sendFrame(frame, () => IsBoundCurrent(presentationId, token, opening, readCurrent));
            if (!sent)
            {
                if (!opening.NamesSameLifetime(readCurrent()))
                    return Drop(emitted, presentationId, token, opening);

                if (!Owns(presentationId, token, opening))
                    return Result(PresentationShadowEmit.None);

                emitter.NoteUnsent();
            }

            return new PresentationShadowTransportResult(
                emitted,
                default(PresentationShadowEmission),
                0U,
                false,
                sent);
        }

        public PresentationShadowTransportResult End(
            uint presentationId,
            PresentationEndCause cause,
            float now,
            PresentationShadowContextReader readCurrent,
            PresentationShadowRecipientReader readRecipients,
            PresentationShadowFrameSender sendFrame)
        {
            if (presentationId == 0U || emitter.PresentationId != presentationId)
                return Result(PresentationShadowEmit.None);

            PresentationShadowTransportContext opening = boundContext;
            object token = boundToken;
            if (readCurrent == null || cause == PresentationEndCause.Load ||
                !opening.NamesSameLifetime(readCurrent()))
            {
                return Drop(PresentationShadowEmit.None, presentationId, token, opening);
            }

            if (readRecipients == null || sendFrame == null)
                return Drop(PresentationShadowEmit.None, presentationId, token, opening);

            int recipients = readRecipients();
            if (!opening.NamesSameLifetime(readCurrent()))
                return Drop(PresentationShadowEmit.None, presentationId, token, opening);
            if (!Owns(presentationId, token, opening))
                return Result(PresentationShadowEmit.None);

            PresentationShadowEmit emitted = emitter.TryEnd(
                cause,
                now,
                recipients,
                out byte[] frame,
                out PresentationShadowEmission summary);
            if (emitted != PresentationShadowEmit.Frame)
            {
                ClearIfOwned(token);
                return new PresentationShadowTransportResult(
                    emitted,
                    summary,
                    0U,
                    false,
                    false);
            }

            bool sent = sendFrame(frame, () => IsBoundCurrent(0U, token, opening, readCurrent));
            if (!sent)
            {
                bool lifetimeChanged = !opening.NamesSameLifetime(readCurrent()) ||
                                       !Owns(0U, token, opening);
                summary = lifetimeChanged
                    ? PresentationShadowEmission.WithoutEndAndUnsent(summary)
                    : PresentationShadowEmission.WithUnsent(summary);
                ClearIfOwned(token);
                return new PresentationShadowTransportResult(
                    emitted,
                    summary,
                    0U,
                    lifetimeChanged,
                    false);
            }

            bool stillOwned = Owns(0U, token, opening);
            ClearIfOwned(token);
            if (!stillOwned)
            {
                summary = PresentationShadowEmission.WithoutEndAndUnsent(summary);
                return new PresentationShadowTransportResult(emitted, summary, 0U, true, false);
            }

            return new PresentationShadowTransportResult(emitted, summary, 0U, false, true);
        }

        public bool IsOpenCurrent(
            uint presentationId,
            PresentationShadowContextReader readCurrent,
            out PresentationShadowTransportResult result)
        {
            result = Result(PresentationShadowEmit.None);
            if (presentationId == 0U || emitter.PresentationId != presentationId)
                return false;

            if (boundToken != null && readCurrent != null && boundContext.NamesSameLifetime(readCurrent()))
                return true;

            result = Drop(PresentationShadowEmit.None, presentationId, boundToken, boundContext);
            return false;
        }

        public bool Reset(out PresentationShadowEmission summary)
        {
            boundContext = default(PresentationShadowTransportContext);
            boundToken = null;
            return emitter.Reset(out summary);
        }

        private bool IsBoundCurrent(
            uint presentationId,
            object token,
            PresentationShadowTransportContext opening,
            PresentationShadowContextReader readCurrent)
        {
            return (presentationId == 0U || emitter.PresentationId == presentationId) &&
                   Owns(presentationId, token, opening) &&
                   readCurrent != null && opening.NamesSameLifetime(readCurrent());
        }

        private bool Owns(
            uint presentationId,
            object token,
            PresentationShadowTransportContext opening)
        {
            return token != null && ReferenceEquals(boundToken, token) &&
                   (presentationId == 0U || emitter.PresentationId == presentationId) &&
                   opening.NamesSameLifetime(boundContext);
        }

        private void ClearIfOwned(object token)
        {
            if (!ReferenceEquals(boundToken, token))
                return;

            boundContext = default(PresentationShadowTransportContext);
            boundToken = null;
        }

        private PresentationShadowTransportResult Drop(
            PresentationShadowEmit emitted,
            uint presentationId,
            object token,
            PresentationShadowTransportContext opening)
        {
            if (!Owns(presentationId, token, opening))
                return Result(PresentationShadowEmit.None);

            boundContext = default(PresentationShadowTransportContext);
            boundToken = null;
            emitter.Reset(out PresentationShadowEmission summary);
            return new PresentationShadowTransportResult(emitted, summary, 0U, true, false);
        }

        private static PresentationShadowTransportResult Result(PresentationShadowEmit emitted)
        {
            return new PresentationShadowTransportResult(
                emitted,
                default(PresentationShadowEmission),
                0U,
                false,
                false);
        }
    }

    /// <summary>
    /// Resolves the local cutscene's end cause only after its captured world
    /// and presentation session are known to remain current.
    /// </summary>
    public static class PresentationShadowEndCausePolicy
    {
        public static PresentationEndCause Resolve(
            bool worldCurrent,
            bool sessionCurrent,
            bool onlineCoopEnabled,
            bool completed,
            bool mirrorsRemoteExecution,
            bool presentationAborted,
            bool recordStillRegistered,
            bool timedOut)
        {
            if (!worldCurrent)
                return PresentationEndCause.Load;
            if (!sessionCurrent)
                return PresentationEndCause.EpochChanged;
            if (completed)
                return PresentationEndCause.Completed;
            if (mirrorsRemoteExecution)
                return PresentationEndCause.Superseded;
            if (presentationAborted)
                return PresentationEndCause.Cancelled;
            if (!recordStillRegistered)
                return timedOut
                    ? PresentationEndCause.TimedOut
                    : PresentationEndCause.Cancelled;
            if (!onlineCoopEnabled)
                return PresentationEndCause.LobbyExit;
            return PresentationEndCause.None;
        }
    }
}
