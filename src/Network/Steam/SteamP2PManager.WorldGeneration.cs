using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// An exact local native-root proof. Network metadata is never sufficient
    /// to publish a generation; the proof is captured only after native load
    /// roots exist and is rechecked at each use.
    /// </summary>
    internal interface IWorldGenerationNativeRootProof
    {
        bool IsCurrent();
        bool SameNativeRoots(IWorldGenerationNativeRootProof other);
    }

    public partial class SteamP2PManager
    {
        private ActorOperationSessionBinding activeWorldGenerationSession;
        private WorldEntryLoadAttempt activeWorldGenerationAttempt;
        private ulong activeWorldGenerationId;
        private IWorldGenerationNativeRootProof activeWorldGenerationRoots;
        private ActorOperationSessionBinding pendingWorldGenerationSession;
        private WorldEntryLoadAttempt pendingWorldGenerationAttempt;

        // Passive teardown fence captured before the released host's own
        // LeaveLobby transition. This generation advances exactly once for
        // that retirement and rejects a reentrant successor admission.
        internal long CurrentWorldEntryAttemptGeneration =>
            worldEntryAttemptGeneration;

        // The local transport nonce, read whenever an envelope is made: it names
        // this player's incarnation to every receiver. The transport's owner
        // sets it; without it an envelope names no incarnation.
        private Func<ulong> WorldEnvelopeNonceSource { get; set; }

        private ulong WorldEnvelopeSenderNonce => WorldEnvelopeNonceSource?.Invoke() ?? 0UL;

        internal bool TryPrepareWorldApplicationPayload(byte[] data,
            out byte[] prepared)
        {
            prepared = null;
            if (data == null || data.Length == 0) return false;
            if (!BinaryProtocolExtensions.IsBinaryMessage(data, data.Length))
            {
                prepared = data;
                return true;
            }

            Op op = (Op)data[0];
            if (op == Op.WorldGenerationEnvelope)
            {
                if (!WorldGenerationEnvelopeCodec.TryRead(data, data.Length,
                        out WorldGenerationEnvelope existing) ||
                    !IsCurrentWorldEnvelope(existing))
                    return false;
                prepared = (byte[])data.Clone();
                return true;
            }

            if (!WorldMessageScopePolicy.IsWorldGenerationMessage(op))
            {
                prepared = data;
                return true;
            }

            ActorOperationSessionBinding session = worldEntrySession;
            ulong generation = ActiveWorldGenerationId;
            IWorldGenerationNativeRootProof roots = activeWorldGenerationRoots;
            if (session == null || generation == 0UL || roots == null ||
                !IsActiveWorldGenerationCurrent(session, generation, roots) ||
                !WorldGenerationEnvelopeCodec.TryWrap(session, generation,
                    WorldEnvelopeSenderNonce, data, out byte[] framed))
                return false;

            prepared = framed;
            return true;
        }

        internal bool IsPreparedWorldApplicationPayloadCurrent(byte[] data)
        {
            if (data == null || data.Length == 0) return false;
            if (!BinaryProtocolExtensions.IsBinaryMessage(data, data.Length)) return true;
            Op op = (Op)data[0];
            if (WorldMessageScopePolicy.IsWorldGenerationMessage(op)) return false;
            if (op != Op.WorldGenerationEnvelope) return true;
            return WorldGenerationEnvelopeCodec.TryRead(data, data.Length,
                    out WorldGenerationEnvelope envelope) &&
                IsCurrentWorldEnvelope(envelope);
        }

        // A queued generation packet can never become current again: a new
        // native activation receives a distinct generation and session
        // bindings are immutable. Transports use this to retire only the stale
        // lifecycle entry while keeping transient send failures retryable.
        internal bool IsPermanentlyStaleWorldGenerationPacket(byte[] data)
        {
            if (!BinaryProtocolExtensions.IsBinaryMessage(data,
                    data?.Length ?? 0)) return false;
            Op op = (Op)data[0];
            if (WorldMessageScopePolicy.IsWorldGenerationMessage(op))
                return true;
            if (op != Op.WorldGenerationEnvelope) return false;
            return !WorldGenerationEnvelopeCodec.TryRead(data, data.Length,
                    out WorldGenerationEnvelope envelope) ||
                !IsCurrentWorldEnvelope(envelope);
        }

        internal bool TryReadCurrentWorldEnvelope(byte[] data, int length,
            out WorldGenerationEnvelope envelope)
        {
            envelope = null;
            return WorldGenerationEnvelopeCodec.TryRead(data, length,
                    out WorldGenerationEnvelope candidate) &&
                IsCurrentWorldEnvelope(candidate) &&
                ((envelope = candidate) != null);
        }

        private bool IsCurrentWorldEnvelope(WorldGenerationEnvelope envelope)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            return envelope != null && session != null &&
                envelope.MatchesSession(session) &&
                IsActiveWorldGenerationCurrent(session,
                    envelope.WorldGenerationId, activeWorldGenerationRoots);
        }

        /// <summary>The active native world's generation, zero until activation.</summary>
        internal ulong ActiveWorldGenerationId
        {
            get
            {
                ActorOperationSessionBinding session = activeWorldGenerationSession;
                IWorldGenerationNativeRootProof roots = activeWorldGenerationRoots;
                return session != null && activeWorldGenerationId != 0UL &&
                    ReferenceEquals(worldEntrySession, session) && roots != null &&
                    roots.IsCurrent() ? activeWorldGenerationId : 0UL;
            }
        }

        // A stable opaque namespace for source/receive sequence custody. The
        // exact admitted session object and generation must both remain active.
        internal bool TryGetActiveWorldGenerationNamespace(
            out object sessionNamespace, out ulong generationId)
        {
            sessionNamespace = null;
            generationId = 0UL;
            ActorOperationSessionBinding session = worldEntrySession;
            IWorldGenerationNativeRootProof roots = activeWorldGenerationRoots;
            ulong generation = activeWorldGenerationId;
            if (session == null || roots == null || generation == 0UL ||
                !ReferenceEquals(activeWorldGenerationSession, session) ||
                !ReferenceEquals(activeWorldGenerationAttempt, activeWorldEntryAttempt) ||
                !roots.IsCurrent()) return false;
            sessionNamespace = session;
            generationId = generation;
            return ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(activeWorldGenerationSession, session) &&
                ReferenceEquals(activeWorldGenerationRoots, roots) &&
                roots.IsCurrent();
        }

        // B2a hooks (see SteamP2PManager.WorldEntry.cs): the departed unstarted attempt's
        // pending generation is retired, and a rebuilt attempt is staged, here.
        partial void CheckUnstartedGenerationPending(WorldEntryLoadAttempt departed, ref bool blocked)
        {
            WorldEntryLoadAttempt pending = pendingWorldGenerationAttempt;
            blocked = pending != null && !ReferenceEquals(pending, departed);
        }

        partial void RetirePendingUnstartedGeneration(WorldEntryLoadAttempt departed)
        {
            if (ReferenceEquals(pendingWorldGenerationAttempt, departed))
            {
                pendingWorldGenerationAttempt = null;
                pendingWorldGenerationSession = null;
            }
        }

        partial void StageUnstartedRebuildCore(WorldEntryLoadAttempt candidate,
            ActorOperationSessionBinding session, ref bool staged)
        {
            staged = StageWorldGeneration(candidate, session, runningJoin: false);
        }

        internal bool StageWorldGeneration(WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session, bool runningJoin)
        {
            if (attempt == null || session == null ||
                !attempt.MatchesSession(session) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt))
                return false;

            if (runningJoin && activeWorldGenerationId == attempt.WorldGenerationId &&
                ReferenceEquals(activeWorldGenerationSession, session) &&
                activeWorldGenerationRoots != null &&
                activeWorldGenerationRoots.IsCurrent())
                return true;

            WorldEntryLoadAttempt currentPending = pendingWorldGenerationAttempt;
            if (currentPending != null && !ReferenceEquals(currentPending, attempt))
                return false;

            pendingWorldGenerationSession = session;
            pendingWorldGenerationAttempt = attempt;
            return ReferenceEquals(pendingWorldGenerationSession, session) &&
                ReferenceEquals(pendingWorldGenerationAttempt, attempt);
        }

        /// <summary>
        /// Installs a generation only for the exact currently admitted attempt
        /// and exact native roots. A same-generation running join leaves the
        /// existing world's authority and participant lifetimes untouched.
        /// </summary>
        internal bool TryActivateWorldGeneration(WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session,
            IWorldGenerationNativeRootProof nativeRoots)
        {
            if (attempt == null || session == null || nativeRoots == null ||
                attempt.WorldGenerationId == 0UL ||
                !ReferenceEquals(worldEntrySession, session) ||
                !attempt.MatchesSession(session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !nativeRoots.IsCurrent())
                return false;

            if (activeWorldGenerationId == attempt.WorldGenerationId &&
                ReferenceEquals(activeWorldGenerationSession, session))
            {
                return activeWorldGenerationRoots != null &&
                    activeWorldGenerationRoots.SameNativeRoots(nativeRoots) &&
                    activeWorldGenerationRoots.IsCurrent() && nativeRoots.IsCurrent();
            }

            if (!ReferenceEquals(pendingWorldGenerationSession, session) ||
                !ReferenceEquals(pendingWorldGenerationAttempt, attempt) ||
                !nativeRoots.IsCurrent() ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !IsCurrentWorldEntryAttempt(attempt))
                return false;

            activeWorldGenerationSession = session;
            activeWorldGenerationAttempt = attempt;
            activeWorldGenerationId = attempt.WorldGenerationId;
            activeWorldGenerationRoots = nativeRoots;
            Reliable?.RetireNativeFragmentAssembliesForWorldGeneration(
                activeWorldGenerationId);
            if (ReferenceEquals(pendingWorldGenerationAttempt, attempt))
            {
                pendingWorldGenerationSession = null;
                pendingWorldGenerationAttempt = null;
            }
            bool installed = activeWorldGenerationId == attempt.WorldGenerationId &&
                ReferenceEquals(activeWorldGenerationSession, session) &&
                ReferenceEquals(activeWorldGenerationAttempt, attempt) &&
                ReferenceEquals(activeWorldGenerationRoots, nativeRoots) &&
                nativeRoots.IsCurrent();
            if (installed)
                RaiseWorldGenerationActivated(attempt.WorldGenerationId);
            return installed;
        }

        /// <summary>
        /// Raised once for each world generation that becomes the active one, after
        /// it is installed, with that generation. A same-generation running join
        /// raises nothing. A subscriber only observes: it cannot refuse or undo the
        /// activation, and a subscriber that throws does not fail it. The host
        /// session's script operations subscribe from the lobby, so this file names
        /// no host-command type.
        /// </summary>
        internal static event Action<ulong> WorldGenerationActivated;

        private static void RaiseWorldGenerationActivated(ulong generation)
        {
            Action<ulong> subscribers = WorldGenerationActivated;
            if (subscribers == null || generation == 0UL)
                return;

            foreach (Delegate subscriber in subscribers.GetInvocationList())
            {
                try
                {
                    ((Action<ulong>)subscriber)(generation);
                }
                catch (Exception)
                {
                    // A failing observer must not turn an installed generation into a failed activation.
                }
            }
        }

        internal bool IsActiveWorldGenerationCurrent(
            ActorOperationSessionBinding session, ulong generationId,
            IWorldGenerationNativeRootProof capturedRoots = null)
        {
            IWorldGenerationNativeRootProof roots = activeWorldGenerationRoots;
            return session != null && generationId != 0UL &&
                generationId == activeWorldGenerationId &&
                ReferenceEquals(activeWorldGenerationSession, session) &&
                ReferenceEquals(worldEntrySession, session) && roots != null &&
                (capturedRoots == null || ReferenceEquals(capturedRoots, roots)) &&
                roots.IsCurrent();
        }

        /// <summary>
        /// Returns the exact proof already installed by the accepted native
        /// continuation. This is intentionally not a root capture: a caller
        /// recovering from a callback may retain this proof only while the
        /// same manager, session, attempt, generation and proof remain active.
        /// </summary>
        internal bool TryCaptureActiveWorldGenerationRoots(
            ActorOperationSessionBinding session, ulong generationId,
            WorldEntryLoadAttempt attempt,
            out IWorldGenerationNativeRootProof capturedRoots)
        {
            capturedRoots = null;
            IWorldGenerationNativeRootProof roots = activeWorldGenerationRoots;
            if (!ReferenceEquals(Instance, this) || session == null ||
                generationId == 0UL || attempt == null ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldGenerationSession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !ReferenceEquals(activeWorldGenerationAttempt, attempt) ||
                attempt.WorldGenerationId != generationId ||
                activeWorldGenerationId != generationId || roots == null ||
                !roots.IsCurrent())
                return false;

            // The proof query is the last callback-capable operation. Close
            // it with passive identity comparisons and do not query the proof
            // again after that final fence.
            if (!ReferenceEquals(Instance, this) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldGenerationSession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !ReferenceEquals(activeWorldGenerationAttempt, attempt) ||
                attempt.WorldGenerationId != generationId ||
                activeWorldGenerationId != generationId ||
                !ReferenceEquals(activeWorldGenerationRoots, roots))
                return false;

            capturedRoots = roots;
            return true;
        }

        internal bool IsActiveWorldGenerationIdCurrent(ulong generationId) =>
            generationId != 0UL && ActiveWorldGenerationId == generationId;

        /// <summary>
        /// Read-only: the exact attempt's world generation is staged for this
        /// exact session and still awaits native activation.
        /// </summary>
        internal bool IsWorldGenerationStagedFor(WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session) =>
            attempt != null && session != null && attempt.MatchesSession(session) &&
            ReferenceEquals(worldEntrySession, session) &&
            ReferenceEquals(activeWorldEntryAttempt, attempt) &&
            ReferenceEquals(pendingWorldGenerationAttempt, attempt) &&
            ReferenceEquals(pendingWorldGenerationSession, session);

        internal bool CancelPendingWorldGeneration(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session)
        {
            if (attempt == null || session == null ||
                !ReferenceEquals(pendingWorldGenerationAttempt, attempt) ||
                !ReferenceEquals(pendingWorldGenerationSession, session))
                return false;
            pendingWorldGenerationAttempt = null;
            pendingWorldGenerationSession = null;
            return true;
        }

        private void RetireWorldGenerationForSessionChange(
            ActorOperationSessionBinding nextSession)
        {
            if (ReferenceEquals(activeWorldGenerationSession, nextSession))
                return;
            // A true application-session change ends the lifetime of an
            // admitted received world. Retire its exact retained source before
            // clearing the roots that authorize the closed owner handle.
            SaveTransferManager.RetireReceivedNativeWorldForLifecycleTeardown();
            activeWorldGenerationSession = null;
            activeWorldGenerationAttempt = null;
            activeWorldGenerationId = 0UL;
            activeWorldGenerationRoots = null;
            pendingWorldGenerationSession = null;
            pendingWorldGenerationAttempt = null;
        }
    }
}
