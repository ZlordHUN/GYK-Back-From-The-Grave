using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    public enum ActorOperationReceiptState : byte
    {
        Reserved = 1,
        Committed = 2,
        DeterministicallyRejected = 3,
        Indeterminate = 4
    }

    /// <summary>
    /// Durable evidence for how a child operation's parent was authorized. A
    /// child admitted under an active scope remains a real committed operation
    /// even if its enclosing parent later becomes indeterminate; preserving that
    /// distinction avoids either losing the child receipt or falsely promoting
    /// the failed parent to Committed.
    /// </summary>
    public enum ActorOperationParentAdmission : byte
    {
        None = 0,
        CommittedReceipt = 1,
        ActiveExecutionScope = 2
    }

    /// <summary>
    /// Which durable heads a committed operation advanced. Character is the
    /// original kind of commit and stays the default for every existing
    /// caller: the acting character's head advances and the campaign head
    /// stays exactly where it was authorized (decision D2 of the host command
    /// path made this strict; it used to tolerate a campaign advance, which
    /// is now CampaignAndCharacter). A shared-world command that changes no
    /// character state has no character head to advance, so it could only be
    /// recorded by inventing a personal mutation or by bypassing the receipt.
    /// Campaign records it honestly: the campaign head advanced and the acting
    /// character's head provably did not. CampaignAndCharacter is for a
    /// handler which states that it changed both. Zero is not a scope, so a
    /// zero-filled record never commits anything. A receipt which records no
    /// mutation (reserved, deterministically rejected, or indeterminate)
    /// always carries Character; the value has no meaning there and is fixed
    /// only so that every receipt has exactly one representation.
    /// </summary>
    public enum ActorOperationMutationScope : byte
    {
        Character = 1,
        Campaign = 2,
        CampaignAndCharacter = 3,

        /// <summary>
        /// A commit that changes no shared or personal state: both heads stay
        /// exactly where they were authorized. Decision W (Q3) gives the host
        /// command lease receipt this scope, so a granted lease is recorded as
        /// a commit that advanced nothing. It is not a rejection.
        /// </summary>
        None = 4
    }

    public enum ActorOperationGateDisposition : byte
    {
        Execute = 1,
        Replay = 2,
        Busy = 3,
        Conflict = 4,
        Rejected = 5
    }

    /// <summary>
    /// Stable, bounded failures produced by the dependency-free receipt gate.
    /// Diagnostics deliberately contain no peer-controlled payload or trigger
    /// text.
    /// </summary>
    public enum ActorOperationGateFailure : byte
    {
        None,
        MissingIdentity,
        ActorMismatch,
        MissingCanonicalPayload,
        OversizedCanonicalPayload,
        MissingAuthorityResolver,
        AuthorityUnavailable,
        AuthorityRejected,
        ReceiptBusy,
        ReceiptConflict,
        ReceiptIndeterminate,
        CapacityExceeded,
        ActorCapacityExceeded,
        ParentContextMismatch,
        ParentReceiptUnavailable,
        WrongThread,
        LeaseNotActive,
        CallbackAlreadyInvoked,
        MissingHandler,
        InvalidTerminalResult,
        OversizedResult,
        ResultRevisionMismatch,
        InvalidPersistenceScope,
        InvalidSnapshot,
        SnapshotScopeMismatch,
        ImportRequiresEmptyGate,
        DuplicateSnapshotKey,
        ExecutionBusy,
        AuthorityResolutionReentry,
        TerminalAuthorityUnavailable,
        TerminalAuthorityMismatch,
        InvalidParentGraph
    }

    /// <summary>
    /// Authority-owned state resolved only after a receipt miss. The typed
    /// adapter must independently resolve the current durable heads and the
    /// exact trigger identity instead of copying them from peer metadata.
    /// </summary>
    public sealed class ActorOperationAuthoritySnapshot
    {
        private ActorOperationAuthoritySnapshot(
            ulong currentSessionEpoch,
            ulong currentCampaignRevision,
            ulong currentCharacterRevision,
            ActorOperationTriggerIdentity expectedTriggerIdentity)
        {
            CurrentSessionEpoch = currentSessionEpoch;
            CurrentCampaignRevision = currentCampaignRevision;
            CurrentCharacterRevision = currentCharacterRevision;
            ExpectedTriggerIdentity = expectedTriggerIdentity;
        }

        public ulong CurrentSessionEpoch { get; }
        public ulong CurrentCampaignRevision { get; }
        public ulong CurrentCharacterRevision { get; }
        public ActorOperationTriggerIdentity ExpectedTriggerIdentity { get; }

        public static bool TryCreate(
            ulong currentSessionEpoch,
            ulong currentCampaignRevision,
            ulong currentCharacterRevision,
            ActorOperationTriggerIdentity expectedTriggerIdentity,
            out ActorOperationAuthoritySnapshot snapshot)
        {
            snapshot = null;
            if (currentSessionEpoch == 0UL ||
                currentCampaignRevision == 0UL ||
                currentCharacterRevision == 0UL ||
                !ActorOperationTriggerIdentity.IsValid(
                    expectedTriggerIdentity))
            {
                return false;
            }

            snapshot = new ActorOperationAuthoritySnapshot(
                currentSessionEpoch,
                currentCampaignRevision,
                currentCharacterRevision,
                expectedTriggerIdentity);
            return true;
        }
    }

    /// <summary>
    /// A terminal handler result. A committed character mutation must advance
    /// the character head and retain the campaign head. A committed
    /// campaign-only mutation must advance the campaign head and retain the
    /// character head, and a committed mixed mutation must advance both. A
    /// deterministic rejection represents no mutation and must retain both
    /// expected heads. The gate enforces those relationships against the
    /// authorized context before recording the result.
    /// </summary>
    public sealed class ActorOperationTerminalResult
    {
        private readonly byte[] canonicalResult;

        private ActorOperationTerminalResult(
            ActorOperationReceiptState state,
            ActorOperationMutationScope mutationScope,
            ulong resultingCampaignRevision,
            ulong resultingCharacterRevision,
            byte[] canonicalResult)
        {
            State = state;
            MutationScope = mutationScope;
            ResultingCampaignRevision = resultingCampaignRevision;
            ResultingCharacterRevision = resultingCharacterRevision;
            this.canonicalResult = (byte[])canonicalResult.Clone();
        }

        public ActorOperationReceiptState State { get; }
        public ActorOperationMutationScope MutationScope { get; }
        public ulong ResultingCampaignRevision { get; }
        public ulong ResultingCharacterRevision { get; }

        public byte[] GetCanonicalResult()
        {
            return (byte[])canonicalResult.Clone();
        }

        /// <summary>
        /// Commit of the acting character's own state. The character head
        /// advances and the campaign head is passed exactly as it was
        /// authorized; the gate refuses the result if that head moved. A
        /// handler which also changed shared campaign state commits through
        /// the mixed factory instead.
        /// </summary>
        public static bool TryCreateCommitted(
            ulong resultingCampaignRevision,
            ulong resultingCharacterRevision,
            byte[] canonicalResult,
            out ActorOperationTerminalResult result)
        {
            return TryCreate(
                ActorOperationReceiptState.Committed,
                ActorOperationMutationScope.Character,
                resultingCampaignRevision,
                resultingCharacterRevision,
                canonicalResult,
                out result);
        }

        /// <summary>
        /// Commit of shared campaign state which changed no character. The
        /// handler passes the acting character's head exactly as it was
        /// authorized; the gate refuses the result if that head moved, so a
        /// campaign-only receipt is also evidence that the operation left the
        /// actor's personal state alone.
        /// </summary>
        public static bool TryCreateCommittedCampaignOnly(
            ulong resultingCampaignRevision,
            ulong unchangedCharacterRevision,
            byte[] canonicalResult,
            out ActorOperationTerminalResult result)
        {
            return TryCreate(
                ActorOperationReceiptState.Committed,
                ActorOperationMutationScope.Campaign,
                resultingCampaignRevision,
                unchangedCharacterRevision,
                canonicalResult,
                out result);
        }

        /// <summary>
        /// Commit which changed both shared campaign state and the acting
        /// character. It requires both heads to advance, so a handler that
        /// promised a shared change cannot record a receipt for half of it,
        /// and a character commit cannot carry a campaign advance along.
        /// </summary>
        public static bool TryCreateCommittedMixed(
            ulong resultingCampaignRevision,
            ulong resultingCharacterRevision,
            byte[] canonicalResult,
            out ActorOperationTerminalResult result)
        {
            return TryCreate(
                ActorOperationReceiptState.Committed,
                ActorOperationMutationScope.CampaignAndCharacter,
                resultingCampaignRevision,
                resultingCharacterRevision,
                canonicalResult,
                out result);
        }

        /// <summary>
        /// Commit that changed no state: the campaign and the acting character
        /// keep the heads they were authorized with. The gate refuses the
        /// result if either head moved. Use it for an answer that is a grant
        /// without a mutation of the shared or personal state (decision W, Q3).
        /// A refusal of the same command is a deterministic rejection instead.
        /// </summary>
        public static bool TryCreateCommittedNoMutation(
            ulong unchangedCampaignRevision,
            ulong unchangedCharacterRevision,
            byte[] canonicalResult,
            out ActorOperationTerminalResult result)
        {
            return TryCreate(
                ActorOperationReceiptState.Committed,
                ActorOperationMutationScope.None,
                unchangedCampaignRevision,
                unchangedCharacterRevision,
                canonicalResult,
                out result);
        }

        public static bool TryCreateDeterministicRejection(
            ulong unchangedCampaignRevision,
            ulong unchangedCharacterRevision,
            byte[] canonicalResult,
            out ActorOperationTerminalResult result)
        {
            return TryCreate(
                ActorOperationReceiptState.DeterministicallyRejected,
                ActorOperationMutationScope.Character,
                unchangedCampaignRevision,
                unchangedCharacterRevision,
                canonicalResult,
                out result);
        }

        private static bool TryCreate(
            ActorOperationReceiptState state,
            ActorOperationMutationScope mutationScope,
            ulong resultingCampaignRevision,
            ulong resultingCharacterRevision,
            byte[] canonicalResult,
            out ActorOperationTerminalResult result)
        {
            result = null;
            if ((state != ActorOperationReceiptState.Committed &&
                 state != ActorOperationReceiptState.DeterministicallyRejected) ||
                !ActorOperationReceiptGate.IsMutationScopeConsistent(
                    state,
                    mutationScope) ||
                resultingCampaignRevision == 0UL ||
                resultingCharacterRevision == 0UL ||
                canonicalResult == null)
            {
                return false;
            }

            result = new ActorOperationTerminalResult(
                state,
                mutationScope,
                resultingCampaignRevision,
                resultingCharacterRevision,
                canonicalResult);
            return true;
        }
    }

    /// <summary>
    /// Immutable receipt value used for replay and persistence adapters. Result
    /// bytes are retained because a digest alone cannot reproduce the original
    /// response. All byte arrays are defensively copied.
    /// </summary>
    public sealed class ActorOperationReceipt
    {
        private readonly byte[] payloadFingerprint;
        private readonly byte[] canonicalResult;
        private readonly byte[] resultFingerprint;

        private ActorOperationReceipt(
            ActorOperationMetadata metadata,
            ActorOperationParentAdmission parentAdmission,
            ActorOperationMutationScope mutationScope,
            byte[] payloadFingerprint,
            ActorOperationReceiptState state,
            byte[] canonicalResult,
            byte[] resultFingerprint,
            ulong resultingCampaignRevision,
            ulong resultingCharacterRevision)
        {
            Metadata = metadata;
            ParentAdmission = parentAdmission;
            MutationScope = mutationScope;
            this.payloadFingerprint =
                payloadFingerprint == null
                    ? null
                    : (byte[])payloadFingerprint.Clone();
            State = state;
            this.canonicalResult = canonicalResult == null
                ? new byte[0]
                : (byte[])canonicalResult.Clone();
            this.resultFingerprint =
                resultFingerprint == null
                    ? null
                    : (byte[])resultFingerprint.Clone();
            ResultingCampaignRevision = resultingCampaignRevision;
            ResultingCharacterRevision = resultingCharacterRevision;
        }

        public ActorOperationMetadata Metadata { get; }
        public ActorOperationParentAdmission ParentAdmission { get; }
        public ActorOperationReceiptState State { get; }

        /// <summary>
        /// Which heads a committed receipt advanced. It is meaningful only
        /// for a Committed receipt; every other state carries Character.
        /// </summary>
        public ActorOperationMutationScope MutationScope { get; }
        public ulong ResultingCampaignRevision { get; }
        public ulong ResultingCharacterRevision { get; }

        public byte[] GetPayloadFingerprint()
        {
            return payloadFingerprint == null
                ? null
                : (byte[])payloadFingerprint.Clone();
        }

        public byte[] GetCanonicalResult()
        {
            return (byte[])canonicalResult.Clone();
        }

        public byte[] GetResultFingerprint()
        {
            return resultFingerprint == null
                ? null
                : (byte[])resultFingerprint.Clone();
        }

        /// <summary>
        /// Factory for a persistence adapter after it has decoded one bounded
        /// record. ActorOperationReceiptGate.TryImport performs the contextual
        /// and configured-size checks before accepting the record.
        /// </summary>
        public static bool TryCreatePersistenceRecord(
            ActorOperationMetadata metadata,
            byte[] payloadFingerprint,
            ActorOperationReceiptState state,
            byte[] canonicalResult,
            byte[] resultFingerprint,
            ulong resultingCampaignRevision,
            ulong resultingCharacterRevision,
            out ActorOperationReceipt receipt)
        {
            ActorOperationParentAdmission parentAdmission =
                metadata != null && metadata.ParentOperationId.HasValue
                    ? ActorOperationParentAdmission.CommittedReceipt
                    : ActorOperationParentAdmission.None;
            return TryCreatePersistenceRecord(
                metadata,
                parentAdmission,
                payloadFingerprint,
                state,
                canonicalResult,
                resultFingerprint,
                resultingCampaignRevision,
                resultingCharacterRevision,
                out receipt);
        }

        /// <summary>
        /// Persistence factory which retains the exact parent-admission evidence
        /// exported by the gate. Persistence adapters must round-trip this value;
        /// inferring ActiveExecutionScope from a failed parent's later state would
        /// turn an unproved child into a replayable receipt.
        /// </summary>
        public static bool TryCreatePersistenceRecord(
            ActorOperationMetadata metadata,
            ActorOperationParentAdmission parentAdmission,
            byte[] payloadFingerprint,
            ActorOperationReceiptState state,
            byte[] canonicalResult,
            byte[] resultFingerprint,
            ulong resultingCampaignRevision,
            ulong resultingCharacterRevision,
            out ActorOperationReceipt receipt)
        {
            return TryCreatePersistenceRecord(
                metadata,
                parentAdmission,
                ActorOperationMutationScope.Character,
                payloadFingerprint,
                state,
                canonicalResult,
                resultFingerprint,
                resultingCampaignRevision,
                resultingCharacterRevision,
                out receipt);
        }

        /// <summary>
        /// Persistence factory which also retains the mutation scope exported
        /// by the gate. The two older overloads record Character, which is
        /// what every receipt was before scopes existed. An adapter must
        /// round-trip the scope: a campaign-only commit rebuilt as Character
        /// claims a character advance its heads do not show, and import
        /// refuses it instead of guessing which head moved. Only a committed
        /// record may name another scope than Character.
        /// </summary>
        public static bool TryCreatePersistenceRecord(
            ActorOperationMetadata metadata,
            ActorOperationParentAdmission parentAdmission,
            ActorOperationMutationScope mutationScope,
            byte[] payloadFingerprint,
            ActorOperationReceiptState state,
            byte[] canonicalResult,
            byte[] resultFingerprint,
            ulong resultingCampaignRevision,
            ulong resultingCharacterRevision,
            out ActorOperationReceipt receipt)
        {
            receipt = null;
            if (metadata == null ||
                !ActorOperationReceiptGate.IsParentAdmissionConsistent(
                    metadata,
                    parentAdmission) ||
                !ActorOperationReceiptGate.IsMutationScopeConsistent(
                    state,
                    mutationScope) ||
                !ActorOperationReceiptGate.HasFingerprintLength(
                    payloadFingerprint) ||
                canonicalResult == null)
            {
                return false;
            }

            if (state == ActorOperationReceiptState.Indeterminate)
            {
                if (canonicalResult.Length != 0 ||
                    resultFingerprint != null ||
                    resultingCampaignRevision != 0UL ||
                    resultingCharacterRevision != 0UL)
                {
                    return false;
                }
            }
            else if (state == ActorOperationReceiptState.Committed ||
                     state ==
                         ActorOperationReceiptState.DeterministicallyRejected)
            {
                if (!ActorOperationReceiptGate.HasFingerprintLength(
                        resultFingerprint) ||
                    resultingCampaignRevision == 0UL ||
                    resultingCharacterRevision == 0UL)
                {
                    return false;
                }
            }
            else if (state != ActorOperationReceiptState.Reserved)
            {
                return false;
            }

            receipt = new ActorOperationReceipt(
                metadata,
                parentAdmission,
                mutationScope,
                payloadFingerprint,
                state,
                canonicalResult,
                resultFingerprint,
                resultingCampaignRevision,
                resultingCharacterRevision);
            return true;
        }

        internal static ActorOperationReceipt Create(
            ReceiptEntry entry,
            ActorOperationReceiptState? stateOverride = null)
        {
            ActorOperationReceiptState state =
                stateOverride ?? entry.State;
            if (state == ActorOperationReceiptState.Indeterminate)
            {
                return new ActorOperationReceipt(
                    entry.Metadata,
                    entry.ParentAdmission,
                    ActorOperationMutationScope.Character,
                    entry.PayloadFingerprint,
                    state,
                    new byte[0],
                    null,
                    0UL,
                    0UL);
            }

            return new ActorOperationReceipt(
                entry.Metadata,
                entry.ParentAdmission,
                entry.MutationScope,
                entry.PayloadFingerprint,
                state,
                entry.CanonicalResult,
                entry.ResultFingerprint,
                entry.ResultingCampaignRevision,
                entry.ResultingCharacterRevision);
        }
    }

    /// <summary>
    /// Versioned, campaign-scope-bound data returned by receipt export. This is a
    /// transport-neutral persistence DTO; the later checkpoint layer owns its
    /// binary container, atomic file promotion, and manifest hash. The version
    /// describes this in-memory shape only. Each receipt carries its mutation
    /// scope, and a container has to store it: no container exists yet, so
    /// adding the scope did not change a persisted format.
    /// </summary>
    public sealed class ActorOperationReceiptSnapshot
    {
        public const byte CurrentVersion = 1;

        private readonly byte[] persistenceScopeFingerprint;
        private readonly ActorOperationReceipt[] receipts;

        private ActorOperationReceiptSnapshot(
            byte version,
            byte[] persistenceScopeFingerprint,
            ActorOperationReceipt[] receipts)
        {
            Version = version;
            this.persistenceScopeFingerprint =
                (byte[])persistenceScopeFingerprint.Clone();
            this.receipts = (ActorOperationReceipt[])receipts.Clone();
        }

        public byte Version { get; }
        public int Count => receipts.Length;

        public byte[] GetPersistenceScopeFingerprint()
        {
            return (byte[])persistenceScopeFingerprint.Clone();
        }

        public ActorOperationReceipt[] GetReceipts()
        {
            return (ActorOperationReceipt[])receipts.Clone();
        }

        public static bool TryCreate(
            byte version,
            byte[] persistenceScopeFingerprint,
            ActorOperationReceipt[] receipts,
            out ActorOperationReceiptSnapshot snapshot)
        {
            snapshot = null;
            if (version != CurrentVersion ||
                !ActorOperationReceiptGate.IsValidPersistenceScope(
                    persistenceScopeFingerprint) ||
                receipts == null)
            {
                return false;
            }

            for (int i = 0; i < receipts.Length; i++)
            {
                if (receipts[i] == null)
                    return false;
            }

            snapshot = new ActorOperationReceiptSnapshot(
                version,
                persistenceScopeFingerprint,
                receipts);
            return true;
        }
    }

    internal struct ActorOperationReceiptKey :
        IEquatable<ActorOperationReceiptKey>,
        IComparable<ActorOperationReceiptKey>
    {
        public ActorOperationReceiptKey(
            ulong sessionEpoch,
            ulong actorSteamId,
            ulong operationId)
        {
            SessionEpoch = sessionEpoch;
            ActorSteamId = actorSteamId;
            OperationId = operationId;
        }

        public ulong SessionEpoch { get; }
        public ulong ActorSteamId { get; }
        public ulong OperationId { get; }

        public bool Equals(ActorOperationReceiptKey other)
        {
            return SessionEpoch == other.SessionEpoch &&
                   ActorSteamId == other.ActorSteamId &&
                   OperationId == other.OperationId;
        }

        public override bool Equals(object obj)
        {
            return obj is ActorOperationReceiptKey &&
                   Equals((ActorOperationReceiptKey)obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = Combine(hash, SessionEpoch);
                hash = Combine(hash, ActorSteamId);
                hash = Combine(hash, OperationId);
                return hash;
            }
        }

        public int CompareTo(ActorOperationReceiptKey other)
        {
            int epoch = SessionEpoch.CompareTo(other.SessionEpoch);
            if (epoch != 0)
                return epoch;
            int actor = ActorSteamId.CompareTo(other.ActorSteamId);
            return actor != 0
                ? actor
                : OperationId.CompareTo(other.OperationId);
        }

        private static int Combine(int hash, ulong value)
        {
            return (hash * 31) ^ (int)value ^ (int)(value >> 32);
        }
    }

    internal sealed class ReceiptEntry
    {
        public ActorOperationReceiptKey Key;
        public ActorOperationMetadata Metadata;
        public ActorOperationParentAdmission ParentAdmission;
        public byte[] PayloadFingerprint;
        public ActorOperationReceiptState State;
        public ActorOperationMutationScope MutationScope;
        public long LeaseId;
        public byte[] CanonicalResult;
        public byte[] ResultFingerprint;
        public ulong ResultingCampaignRevision;
        public ulong ResultingCharacterRevision;
        public ReceiptExecutionPhase ExecutionPhase;
    }

    internal enum ReceiptExecutionPhase : byte
    {
        None = 0,
        Preparing = 1,
        Running = 2
    }

    /// <summary>
    /// Ambient inspection for actor-sensitive code already executing through a
    /// receipt gate. The ambient value is thread-local and never crosses a yield,
    /// task, or callback by itself; delayed work must use a gate-owned binding.
    /// </summary>
    public static class ActorOperationExecution
    {
        public static bool TryGetCurrent(out ActorOperationContext context)
        {
            return ActorOperationReceiptGate.TryGetAmbientContext(out context);
        }

        public static bool TryRequireCurrentActor(
            ulong expectedActorSteamId,
            out ActorOperationContext context,
            out ActorOperationGateFailure failure)
        {
            context = null;
            if (expectedActorSteamId == 0UL ||
                !TryGetCurrent(out ActorOperationContext current))
            {
                failure = ActorOperationGateFailure.MissingIdentity;
                return false;
            }
            if (current.AuthenticatedActorSteamId != expectedActorSteamId)
            {
                failure = ActorOperationGateFailure.ActorMismatch;
                return false;
            }

            context = current;
            failure = ActorOperationGateFailure.None;
            return true;
        }
    }

    /// <summary>
    /// One reserved execution. It is deliberately not an authority token on its
    /// own: the owning gate revalidates state whenever it enters a synchronous or
    /// bound callback scope. Disposing an unfinished lease records an
    /// indeterminate tombstone rather than making the operation executable again.
    /// </summary>
    public sealed class ActorOperationLease : IDisposable
    {
        private readonly ActorOperationReceiptGate gate;
        private readonly ActorOperationReceiptKey key;
        private readonly long leaseId;
        private readonly int ownerThreadId;
        private readonly Func<ActorOperationIdentityContext,
            ActorOperationAuthoritySnapshot> authorityResolver;
        private int boundCallbackInvoked;

        internal ActorOperationLease(
            ActorOperationReceiptGate gate,
            ActorOperationReceiptKey key,
            long leaseId,
            int ownerThreadId,
            ActorOperationContext context,
            Func<ActorOperationIdentityContext,
                ActorOperationAuthoritySnapshot> authorityResolver)
        {
            this.gate = gate;
            this.key = key;
            this.leaseId = leaseId;
            this.ownerThreadId = ownerThreadId;
            Context = context;
            this.authorityResolver = authorityResolver;
        }

        public ActorOperationContext Context { get; }

        public bool TryRun(
            Func<ActorOperationContext, ActorOperationTerminalResult> handler,
            out ActorOperationReceipt receipt,
            out ActorOperationGateFailure failure)
        {
            receipt = null;
            if (handler == null)
            {
                failure = ActorOperationGateFailure.MissingHandler;
                return false;
            }

            if (!gate.TryEnterScope(
                    this,
                    revalidateAuthority: true,
                    out ActorOperationExecutionScope scope,
                    out failure))
            {
                return false;
            }

            try
            {
                ActorOperationTerminalResult result = handler(Context);
                if (!gate.TryComplete(this, result, out receipt, out failure))
                {
                    gate.MarkIndeterminateWithActiveAncestors(this);
                    return false;
                }
                return true;
            }
            catch
            {
                gate.MarkIndeterminateWithActiveAncestors(this);
                throw;
            }
            finally
            {
                scope.Dispose();
            }
        }

        /// <summary>
        /// One-shot delayed binding that also creates the terminal receipt before
        /// returning from the callback invocation. The one-shot state belongs to
        /// the lease, not to an individual wrapper, so creating two wrappers can
        /// never execute the reserved mutation twice.
        /// </summary>
        public Action BindOnceAndComplete(
            Func<ActorOperationContext, ActorOperationTerminalResult> callback,
            Action<ActorOperationGateFailure> rejected = null,
            Action<ActorOperationReceipt> completed = null)
        {
            if (callback == null)
                throw new ArgumentNullException(nameof(callback));

            return delegate
            {
                if (ActorOperationReceiptGate.IsAuthorityResolutionActive)
                {
                    rejected?.Invoke(
                        ActorOperationGateFailure.AuthorityResolutionReentry);
                    return;
                }
                if (Interlocked.Exchange(ref boundCallbackInvoked, 1) != 0)
                {
                    rejected?.Invoke(
                        ActorOperationGateFailure.CallbackAlreadyInvoked);
                    return;
                }

                try
                {
                    if (!gate.TryInvokeBoundAndComplete(
                            this,
                            callback,
                            out ActorOperationReceipt receipt,
                            out ActorOperationGateFailure failure))
                    {
                        gate.MarkIndeterminateWithActiveAncestors(this);
                        rejected?.Invoke(failure);
                        return;
                    }

                    completed?.Invoke(receipt);
                }
                catch
                {
                    gate.MarkIndeterminateWithActiveAncestors(this);
                    throw;
                }
            };
        }

        public void Dispose()
        {
            gate.Abandon(this);
        }

        internal ActorOperationReceiptKey Key => key;
        internal long LeaseId => leaseId;
        internal int OwnerThreadId => ownerThreadId;
        internal ActorOperationReceiptGate Gate => gate;
        internal Func<ActorOperationIdentityContext,
            ActorOperationAuthoritySnapshot> AuthorityResolver =>
                authorityResolver;

    }

    internal sealed class ActorOperationExecutionScope : IDisposable
    {
        private readonly ActorOperationReceiptGate.ExecutionFrame frame;
        private int disposed;

        internal ActorOperationExecutionScope(
            ActorOperationReceiptGate.ExecutionFrame frame)
        {
            this.frame = frame;
        }

        public void Dispose()
        {
            // A successfully disposed scope is permanently inert. Check this
            // before comparing ambient frames so a stale second Dispose cannot
            // poison an unrelated operation which later occupies this thread.
            // Wrong-thread and out-of-order first attempts deliberately leave
            // disposed clear so the owner can still perform its structured
            // unwind.
            if (Volatile.Read(ref disposed) != 0)
                return;

            if (Thread.CurrentThread.ManagedThreadId != frame.ThreadId)
            {
                // Taint the operation, but leave the owning thread responsible
                // for unwinding its ambient frame and execution claim. Consuming
                // the one-shot here would reopen the serialized lane while the
                // owner could still be inside its handler.
                frame.Gate.MarkIndeterminate(frame.Lease);
                return;
            }

            if (!ActorOperationReceiptGate.IsCurrentExecutionFrame(frame))
            {
                // Preserve the owner's eventual structured unwind. An
                // out-of-order call taints the whole ambient chain but does not
                // consume this scope's later, correctly ordered Dispose.
                ActorOperationReceiptGate.TaintCurrentExecutionStack();
                return;
            }

            if (Interlocked.Exchange(ref disposed, 1) == 0)
                ActorOperationReceiptGate.ExitScope(frame);
        }
    }

    /// <summary>
    /// Bounded in-memory admission, execution, replay, and receipt store for
    /// actor-owned mutations. It is dependency-free and deliberately does not
    /// claim crash atomicity: the checkpoint layer must persist a character
    /// mutation and its exported receipt in one transaction.
    /// </summary>
    public sealed class ActorOperationReceiptGate
    {
        public const int FingerprintBytes = 32;
        public const int DefaultCapacity = 4096;
        public const int DefaultPerActorCapacity = 1024;
        public const int MaximumCapacity = 65536;
        public const int DefaultMaximumCanonicalPayloadBytes = 65536;
        public const int MaximumCanonicalPayloadBytes = 1048576;
        public const int DefaultMaximumResultBytes = 4096;
        public const int MaximumResultBytes = 65536;

        private static readonly byte[] PayloadFingerprintDomain =
            Encoding.ASCII.GetBytes(
                "gkcoop.actor-operation.payload.v1\0");
        private static readonly byte[] ResultFingerprintDomain =
            Encoding.ASCII.GetBytes(
                "gkcoop.actor-operation.result.v1\0");

        [ThreadStatic]
        private static ExecutionFrame currentFrame;

        [ThreadStatic]
        private static int authorityResolutionDepth;

        private readonly object sync = new object();
        private readonly Dictionary<ActorOperationReceiptKey, ReceiptEntry>
            entries =
                new Dictionary<ActorOperationReceiptKey, ReceiptEntry>();
        private readonly Dictionary<ulong, int> actorReceiptCounts =
            new Dictionary<ulong, int>();
        private readonly int capacity;
        private readonly int perActorCapacity;
        private readonly int maximumCanonicalPayloadBytes;
        private readonly int maximumResultBytes;
        private long nextLeaseId;
        private int executionOwnerThreadId;
        private int executionDepth;

        internal sealed class ExecutionFrame
        {
            public ExecutionFrame Previous;
            public ActorOperationReceiptGate Gate;
            public ActorOperationLease Lease;
            public ActorOperationContext Context;
            public int ThreadId;
            public int ExecutionClaimed;
            public int Poisoned;
        }

        public ActorOperationReceiptGate()
            : this(
                DefaultCapacity,
                DefaultPerActorCapacity,
                DefaultMaximumCanonicalPayloadBytes,
                DefaultMaximumResultBytes)
        {
        }

        public ActorOperationReceiptGate(
            int capacity,
            int maximumCanonicalPayloadBytes,
            int maximumResultBytes)
            : this(
                capacity,
                capacity < DefaultPerActorCapacity
                    ? capacity
                    : DefaultPerActorCapacity,
                maximumCanonicalPayloadBytes,
                maximumResultBytes)
        {
        }

        public ActorOperationReceiptGate(
            int capacity,
            int perActorCapacity,
            int maximumCanonicalPayloadBytes,
            int maximumResultBytes)
        {
            if (capacity <= 0 || capacity > MaximumCapacity)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            if (perActorCapacity <= 0 || perActorCapacity > capacity)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(perActorCapacity));
            }
            if (maximumCanonicalPayloadBytes < 0 ||
                maximumCanonicalPayloadBytes > MaximumCanonicalPayloadBytes)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximumCanonicalPayloadBytes));
            }
            if (maximumResultBytes < 0 ||
                maximumResultBytes > MaximumResultBytes)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximumResultBytes));
            }

            this.capacity = capacity;
            this.perActorCapacity = perActorCapacity;
            this.maximumCanonicalPayloadBytes =
                maximumCanonicalPayloadBytes;
            this.maximumResultBytes = maximumResultBytes;
        }

        public int Capacity => capacity;
        public int PerActorCapacity => perActorCapacity;
        public int MaximumAcceptedCanonicalPayloadBytes =>
            maximumCanonicalPayloadBytes;
        public int MaximumAcceptedResultBytes => maximumResultBytes;

        public int ReceiptCount
        {
            get
            {
                lock (sync)
                    return entries.Count;
            }
        }

        /// <summary>
        /// Look up or reserve one operation. Exact receipt lookup happens before
        /// the lazy authority resolver is called, allowing a retry to replay its
        /// original result after durable heads have advanced.
        /// </summary>
        public bool TryBegin(
            ActorOperationIdentityContext identity,
            byte[] canonicalPayload,
            Func<ActorOperationIdentityContext,
                ActorOperationAuthoritySnapshot> resolveAuthorityOnMiss,
            out ActorOperationGateDisposition disposition,
            out ActorOperationLease lease,
            out ActorOperationReceipt receipt,
            out ActorOperationGateFailure failure)
        {
            return TryBegin(
                identity,
                canonicalPayload,
                resolveAuthorityOnMiss,
                out disposition,
                out lease,
                out receipt,
                out failure,
                out ActorOperationFailure _);
        }

        /// <summary>
        /// The same admission, additionally naming which authority rule turned
        /// a new operation away. AuthorityRejected alone cannot tell a stale
        /// campaign head from a stale character head, a wrong trigger or a
        /// wrong parent, and a caller that answers a remote sender needs that
        /// distinction to say what the sender must refresh. authorityFailure
        /// is None unless failure is AuthorityRejected; it is a closed enum
        /// and never carries peer text. Nothing else differs from the shorter
        /// overload, which delegates here.
        /// </summary>
        public bool TryBegin(
            ActorOperationIdentityContext identity,
            byte[] canonicalPayload,
            Func<ActorOperationIdentityContext,
                ActorOperationAuthoritySnapshot> resolveAuthorityOnMiss,
            out ActorOperationGateDisposition disposition,
            out ActorOperationLease lease,
            out ActorOperationReceipt receipt,
            out ActorOperationGateFailure failure,
            out ActorOperationFailure authorityFailure)
        {
            disposition = ActorOperationGateDisposition.Rejected;
            lease = null;
            receipt = null;
            authorityFailure = ActorOperationFailure.None;

            if (authorityResolutionDepth > 0)
            {
                failure =
                    ActorOperationGateFailure.AuthorityResolutionReentry;
                return false;
            }

            if (identity == null)
            {
                failure = ActorOperationGateFailure.MissingIdentity;
                return false;
            }
            if (canonicalPayload == null)
            {
                failure = ActorOperationGateFailure.MissingCanonicalPayload;
                return false;
            }
            if (canonicalPayload.Length > maximumCanonicalPayloadBytes)
            {
                failure = ActorOperationGateFailure.OversizedCanonicalPayload;
                return false;
            }
            byte[] payloadFingerprint =
                ComputeFingerprint(PayloadFingerprintDomain, canonicalPayload);
            ActorOperationReceiptKey key = KeyFor(identity.Metadata);

            if (TryResolveExisting(
                    key,
                    identity.Metadata,
                    payloadFingerprint,
                    out disposition,
                    out receipt,
                    out failure))
            {
                return disposition == ActorOperationGateDisposition.Replay;
            }
            if (disposition != ActorOperationGateDisposition.Execute)
                return false;
            if (resolveAuthorityOnMiss == null)
            {
                disposition = ActorOperationGateDisposition.Rejected;
                failure =
                    ActorOperationGateFailure.MissingAuthorityResolver;
                return false;
            }

            lock (sync)
            {
                if (entries.Count >= capacity)
                {
                    disposition = ActorOperationGateDisposition.Rejected;
                    failure = ActorOperationGateFailure.CapacityExceeded;
                    return false;
                }
                if (GetActorReceiptCountUnderLock(
                        identity.AuthenticatedActorSteamId) >=
                    perActorCapacity)
                {
                    disposition = ActorOperationGateDisposition.Rejected;
                    failure =
                        ActorOperationGateFailure.ActorCapacityExceeded;
                    return false;
                }
            }

            if (!TryResolveAuthorizedParent(
                    identity.Metadata,
                    out ulong? authorizedParent,
                    out ActorOperationParentAdmission parentAdmission,
                    out failure))
            {
                disposition = ActorOperationGateDisposition.Rejected;
                return false;
            }

            ActorOperationAuthoritySnapshot authority =
                InvokeAuthorityResolver(
                    resolveAuthorityOnMiss,
                    identity);

            if (authority == null)
            {
                disposition = ActorOperationGateDisposition.Rejected;
                failure = ActorOperationGateFailure.AuthorityUnavailable;
                return false;
            }

            if (!ActorOperationContext.TryCreateAfterReceiptMiss(
                    identity,
                    authority.CurrentSessionEpoch,
                    authority.CurrentCampaignRevision,
                    authority.CurrentCharacterRevision,
                    authority.ExpectedTriggerIdentity,
                    authorizedParent,
                    out ActorOperationContext context,
                    out ActorOperationFailure rejectedBy))
            {
                disposition = ActorOperationGateDisposition.Rejected;
                failure = ActorOperationGateFailure.AuthorityRejected;
                authorityFailure = rejectedBy;
                return false;
            }

            lock (sync)
            {
                if (entries.TryGetValue(key, out ReceiptEntry raced))
                {
                    return ResolveExistingUnderLock(
                        raced,
                        identity.Metadata,
                        payloadFingerprint,
                        out disposition,
                        out receipt,
                        out failure);
                }
                if (entries.Count >= capacity)
                {
                    disposition = ActorOperationGateDisposition.Rejected;
                    failure = ActorOperationGateFailure.CapacityExceeded;
                    return false;
                }
                if (GetActorReceiptCountUnderLock(
                        identity.AuthenticatedActorSteamId) >=
                    perActorCapacity)
                {
                    disposition = ActorOperationGateDisposition.Rejected;
                    failure =
                        ActorOperationGateFailure.ActorCapacityExceeded;
                    return false;
                }

                long leaseId = NextLeaseIdUnderLock();
                var entry = new ReceiptEntry
                {
                    Key = key,
                    Metadata = identity.Metadata,
                    ParentAdmission = parentAdmission,
                    PayloadFingerprint = payloadFingerprint,
                    State = ActorOperationReceiptState.Reserved,
                    MutationScope = ActorOperationMutationScope.Character,
                    LeaseId = leaseId,
                    CanonicalResult = new byte[0]
                };
                entries.Add(key, entry);
                IncrementActorReceiptCountUnderLock(
                    identity.AuthenticatedActorSteamId);
                lease = new ActorOperationLease(
                    this,
                    key,
                    leaseId,
                    Thread.CurrentThread.ManagedThreadId,
                    context,
                    resolveAuthorityOnMiss);
            }

            disposition = ActorOperationGateDisposition.Execute;
            failure = ActorOperationGateFailure.None;
            return true;
        }

        public bool TryExport(
            byte[] persistenceScopeFingerprint,
            out ActorOperationReceiptSnapshot snapshot,
            out ActorOperationGateFailure failure)
        {
            snapshot = null;
            if (!IsValidPersistenceScope(persistenceScopeFingerprint))
            {
                failure = ActorOperationGateFailure.InvalidPersistenceScope;
                return false;
            }

            List<KeyValuePair<ActorOperationReceiptKey,
                ActorOperationReceipt>> ordered;
            lock (sync)
            {
                if (executionDepth != 0)
                {
                    failure = ActorOperationGateFailure.ExecutionBusy;
                    return false;
                }
                foreach (ReceiptEntry entry in entries.Values)
                {
                    // A Reserved entry still has a live lease which may execute
                    // after this lock is released. Exporting a synthetic
                    // Indeterminate DTO for it would let the durable checkpoint
                    // disagree with a later mutation in this gate.
                    if (entry.State == ActorOperationReceiptState.Reserved)
                    {
                        failure = ActorOperationGateFailure.ExecutionBusy;
                        return false;
                    }
                }
                if (!TryValidateParentGraph(
                        entries,
                        out failure))
                {
                    return false;
                }
                ordered = new List<KeyValuePair<ActorOperationReceiptKey,
                    ActorOperationReceipt>>(entries.Count);
                foreach (KeyValuePair<ActorOperationReceiptKey, ReceiptEntry>
                             pair in entries)
                {
                    ordered.Add(
                        new KeyValuePair<ActorOperationReceiptKey,
                            ActorOperationReceipt>(
                            pair.Key,
                            ActorOperationReceipt.Create(
                                pair.Value)));
                }
            }
            ordered.Sort(delegate(
                KeyValuePair<ActorOperationReceiptKey, ActorOperationReceipt> left,
                KeyValuePair<ActorOperationReceiptKey, ActorOperationReceipt> right)
            {
                return left.Key.CompareTo(right.Key);
            });

            var records = new ActorOperationReceipt[ordered.Count];
            for (int i = 0; i < ordered.Count; i++)
                records[i] = ordered[i].Value;

            if (!ActorOperationReceiptSnapshot.TryCreate(
                    ActorOperationReceiptSnapshot.CurrentVersion,
                    persistenceScopeFingerprint,
                    records,
                    out snapshot))
            {
                failure = ActorOperationGateFailure.InvalidSnapshot;
                return false;
            }

            failure = ActorOperationGateFailure.None;
            return true;
        }

        /// <summary>
        /// Validate every record into a temporary map and publish it only if this
        /// gate is still empty. There is no partial merge and no eviction.
        /// </summary>
        public bool TryImport(
            ActorOperationReceiptSnapshot snapshot,
            byte[] expectedPersistenceScopeFingerprint,
            out ActorOperationGateFailure failure)
        {
            if (authorityResolutionDepth > 0)
            {
                failure =
                    ActorOperationGateFailure.AuthorityResolutionReentry;
                return false;
            }
            if (snapshot == null ||
                snapshot.Version !=
                    ActorOperationReceiptSnapshot.CurrentVersion)
            {
                failure = ActorOperationGateFailure.InvalidSnapshot;
                return false;
            }
            if (!IsValidPersistenceScope(expectedPersistenceScopeFingerprint))
            {
                failure = ActorOperationGateFailure.InvalidPersistenceScope;
                return false;
            }
            if (!BytesEqual(
                    snapshot.GetPersistenceScopeFingerprint(),
                    expectedPersistenceScopeFingerprint))
            {
                failure = ActorOperationGateFailure.SnapshotScopeMismatch;
                return false;
            }

            ActorOperationReceipt[] records = snapshot.GetReceipts();
            if (records.Length > capacity)
            {
                failure = ActorOperationGateFailure.CapacityExceeded;
                return false;
            }

            var imported =
                new Dictionary<ActorOperationReceiptKey, ReceiptEntry>(
                    records.Length);
            var importedActorCounts = new Dictionary<ulong, int>();
            for (int i = 0; i < records.Length; i++)
            {
                if (!TryCreateImportedEntry(
                        records[i],
                        out ReceiptEntry entry,
                        out failure))
                {
                    return false;
                }
                if (imported.ContainsKey(entry.Key))
                {
                    failure = ActorOperationGateFailure.DuplicateSnapshotKey;
                    return false;
                }
                int actorCount = 0;
                importedActorCounts.TryGetValue(
                    entry.Key.ActorSteamId,
                    out actorCount);
                if (actorCount >= perActorCapacity)
                {
                    failure =
                        ActorOperationGateFailure.ActorCapacityExceeded;
                    return false;
                }
                imported.Add(entry.Key, entry);
                importedActorCounts[entry.Key.ActorSteamId] = actorCount + 1;
            }
            if (!TryValidateParentGraph(imported, out failure))
                return false;

            lock (sync)
            {
                if (entries.Count != 0)
                {
                    failure =
                        ActorOperationGateFailure.ImportRequiresEmptyGate;
                    return false;
                }
                foreach (KeyValuePair<ActorOperationReceiptKey, ReceiptEntry>
                             pair in imported)
                {
                    entries.Add(pair.Key, pair.Value);
                }
                foreach (KeyValuePair<ulong, int> pair in importedActorCounts)
                    actorReceiptCounts.Add(pair.Key, pair.Value);
            }

            failure = ActorOperationGateFailure.None;
            return true;
        }

        /// <summary>
        /// The exact payload fingerprint this gate stores in a receipt. A
        /// request or result frame which binds itself to canonical payload
        /// bytes must use this value so the domain separator has one owner;
        /// a second copy of it would let a client and the host silently
        /// disagree about which request a result answers. A null array has no
        /// fingerprint and returns null instead of throwing on peer input.
        /// </summary>
        public static byte[] ComputePayloadFingerprint(byte[] canonicalPayload)
        {
            return canonicalPayload == null
                ? null
                : ComputeFingerprint(
                    PayloadFingerprintDomain,
                    canonicalPayload);
        }

        /// <summary>
        /// The exact result fingerprint this gate stores beside a committed or
        /// deterministically rejected result. It is domain-separated from the
        /// payload fingerprint, so equal bytes never produce equal digests
        /// across the two roles. A null array returns null.
        /// </summary>
        public static byte[] ComputeResultFingerprint(byte[] canonicalResult)
        {
            return canonicalResult == null
                ? null
                : ComputeFingerprint(
                    ResultFingerprintDomain,
                    canonicalResult);
        }

        public static string GetDiagnosticCode(
            ActorOperationGateFailure failure)
        {
            switch (failure)
            {
                case ActorOperationGateFailure.None:
                    return "actor_receipt.ok";
                case ActorOperationGateFailure.MissingIdentity:
                    return "actor_receipt.missing_identity";
                case ActorOperationGateFailure.ActorMismatch:
                    return "actor_receipt.actor_mismatch";
                case ActorOperationGateFailure.MissingCanonicalPayload:
                    return "actor_receipt.missing_payload";
                case ActorOperationGateFailure.OversizedCanonicalPayload:
                    return "actor_receipt.payload_too_large";
                case ActorOperationGateFailure.MissingAuthorityResolver:
                    return "actor_receipt.missing_authority";
                case ActorOperationGateFailure.AuthorityUnavailable:
                    return "actor_receipt.authority_unavailable";
                case ActorOperationGateFailure.AuthorityRejected:
                    return "actor_receipt.authority_rejected";
                case ActorOperationGateFailure.ReceiptBusy:
                    return "actor_receipt.busy";
                case ActorOperationGateFailure.ReceiptConflict:
                    return "actor_receipt.conflict";
                case ActorOperationGateFailure.ReceiptIndeterminate:
                    return "actor_receipt.indeterminate";
                case ActorOperationGateFailure.CapacityExceeded:
                    return "actor_receipt.capacity";
                case ActorOperationGateFailure.ActorCapacityExceeded:
                    return "actor_receipt.actor_capacity";
                case ActorOperationGateFailure.ParentContextMismatch:
                    return "actor_receipt.parent_context";
                case ActorOperationGateFailure.ParentReceiptUnavailable:
                    return "actor_receipt.parent_unavailable";
                case ActorOperationGateFailure.WrongThread:
                    return "actor_receipt.wrong_thread";
                case ActorOperationGateFailure.LeaseNotActive:
                    return "actor_receipt.lease_inactive";
                case ActorOperationGateFailure.CallbackAlreadyInvoked:
                    return "actor_receipt.callback_repeated";
                case ActorOperationGateFailure.MissingHandler:
                    return "actor_receipt.missing_handler";
                case ActorOperationGateFailure.InvalidTerminalResult:
                    return "actor_receipt.invalid_result";
                case ActorOperationGateFailure.OversizedResult:
                    return "actor_receipt.result_too_large";
                case ActorOperationGateFailure.ResultRevisionMismatch:
                    return "actor_receipt.result_revision";
                case ActorOperationGateFailure.InvalidPersistenceScope:
                    return "actor_receipt.invalid_scope";
                case ActorOperationGateFailure.InvalidSnapshot:
                    return "actor_receipt.invalid_snapshot";
                case ActorOperationGateFailure.SnapshotScopeMismatch:
                    return "actor_receipt.scope_mismatch";
                case ActorOperationGateFailure.ImportRequiresEmptyGate:
                    return "actor_receipt.import_nonempty";
                case ActorOperationGateFailure.DuplicateSnapshotKey:
                    return "actor_receipt.duplicate_snapshot_key";
                case ActorOperationGateFailure.ExecutionBusy:
                    return "actor_receipt.execution_busy";
                case ActorOperationGateFailure.AuthorityResolutionReentry:
                    return "actor_receipt.authority_reentry";
                case ActorOperationGateFailure.TerminalAuthorityUnavailable:
                    return "actor_receipt.terminal_authority_unavailable";
                case ActorOperationGateFailure.TerminalAuthorityMismatch:
                    return "actor_receipt.terminal_authority_mismatch";
                case ActorOperationGateFailure.InvalidParentGraph:
                    return "actor_receipt.invalid_parent_graph";
                default:
                    return "actor_receipt.unknown_failure";
            }
        }

        internal static bool TryGetAmbientContext(
            out ActorOperationContext context)
        {
            // Authority resolvers are read-only evidence providers. A terminal
            // resolver runs while the operation's execution frame is still
            // installed, but it must not inherit that actor authority through
            // the ambient inspection API.
            if (authorityResolutionDepth > 0)
            {
                context = null;
                return false;
            }

            ExecutionFrame frame = currentFrame;
            if (frame == null)
            {
                context = null;
                return false;
            }
            if (Volatile.Read(ref frame.Poisoned) != 0 ||
                !frame.Gate.IsLeaseReserved(frame.Lease))
            {
                TaintCurrentThreadStack();
                context = null;
                return false;
            }

            context = frame.Context;
            return true;
        }

        internal static bool IsCurrentExecutionFrame(ExecutionFrame frame)
        {
            return frame != null &&
                   Thread.CurrentThread.ManagedThreadId == frame.ThreadId &&
                   object.ReferenceEquals(currentFrame, frame);
        }

        internal static void TaintCurrentExecutionStack()
        {
            TaintCurrentThreadStack();
        }

        internal bool TryEnterScope(
            ActorOperationLease lease,
            bool revalidateAuthority,
            out ActorOperationExecutionScope scope,
            out ActorOperationGateFailure failure)
        {
            scope = null;
            if (lease == null || lease.Context == null ||
                !object.ReferenceEquals(lease.Gate, this))
            {
                failure = ActorOperationGateFailure.LeaseNotActive;
                return false;
            }
            if (authorityResolutionDepth > 0)
            {
                failure =
                    ActorOperationGateFailure.AuthorityResolutionReentry;
                return false;
            }
            if (Thread.CurrentThread.ManagedThreadId != lease.OwnerThreadId)
            {
                failure = ActorOperationGateFailure.WrongThread;
                return false;
            }
            if (!TryAcquireExecution(out failure))
                return false;

            bool releaseExecution = true;
            bool executionPreparationClaimed = false;
            try
            {
                if (!TryClaimExecutionPreparation(lease, out failure))
                    return false;
                executionPreparationClaimed = true;

                if (revalidateAuthority &&
                    !TryRevalidateAuthority(lease, out failure))
                {
                    return false;
                }

                if (!TryValidateEntryParent(lease.Context.Metadata, out failure))
                    return false;

                if (!TryPromoteExecutionToRunning(lease, out failure))
                    return false;

                var frame = new ExecutionFrame
                {
                    Previous = currentFrame,
                    Gate = this,
                    Lease = lease,
                    Context = lease.Context,
                    ThreadId = Thread.CurrentThread.ManagedThreadId,
                    ExecutionClaimed = 1
                };
                currentFrame = frame;
                scope = new ActorOperationExecutionScope(frame);
                executionPreparationClaimed = false;
                releaseExecution = false;
                failure = ActorOperationGateFailure.None;
                return true;
            }
            finally
            {
                if (releaseExecution)
                {
                    if (executionPreparationClaimed)
                        ReleaseUnenteredExecutionClaim(lease);
                    ReleaseExecution();
                }
            }
        }

        internal static void ExitScope(ExecutionFrame frame)
        {
            if (frame == null)
                return;
            if (Thread.CurrentThread.ManagedThreadId != frame.ThreadId ||
                !object.ReferenceEquals(currentFrame, frame))
            {
                frame.Gate.MarkIndeterminate(frame.Lease);
                if (Thread.CurrentThread.ManagedThreadId == frame.ThreadId)
                    TaintCurrentThreadStack();
                return;
            }

            frame.Gate.EndExecutionClaim(frame.Lease);
            currentFrame = frame.Previous;
            ReleaseFrameExecution(frame);
        }

        internal bool TryComplete(
            ActorOperationLease lease,
            ActorOperationTerminalResult result,
            out ActorOperationReceipt receipt,
            out ActorOperationGateFailure failure)
        {
            receipt = null;
            if (lease == null || result == null ||
                (result.State != ActorOperationReceiptState.Committed &&
                 result.State !=
                     ActorOperationReceiptState.DeterministicallyRejected) ||
                !IsMutationScopeConsistent(
                    result.State,
                    result.MutationScope))
            {
                failure = ActorOperationGateFailure.InvalidTerminalResult;
                return false;
            }
            if (Thread.CurrentThread.ManagedThreadId != lease.OwnerThreadId)
            {
                failure = ActorOperationGateFailure.WrongThread;
                return false;
            }

            ExecutionFrame active = currentFrame;
            bool completingInsideOwnScope =
                active != null &&
                object.ReferenceEquals(active.Gate, this) &&
                object.ReferenceEquals(active.Lease, lease);
            if (!completingInsideOwnScope)
            {
                failure = ActorOperationGateFailure.LeaseNotActive;
                return false;
            }
            if (!IsLeaseReserved(lease))
            {
                failure = ActorOperationGateFailure.LeaseNotActive;
                return false;
            }

            byte[] canonicalResult = result.GetCanonicalResult();
            if (canonicalResult.Length > maximumResultBytes)
            {
                failure = ActorOperationGateFailure.OversizedResult;
                return false;
            }

            ActorOperationMetadata metadata = lease.Context.Metadata;
            if (!AreTerminalHeadsConsistent(
                    result.State,
                    result.MutationScope,
                    metadata.ExpectedCampaignRevision,
                    metadata.ExpectedCharacterRevision,
                    result.ResultingCampaignRevision,
                    result.ResultingCharacterRevision))
            {
                failure = ActorOperationGateFailure.ResultRevisionMismatch;
                return false;
            }

            if (!TryValidateTerminalAuthority(
                    lease,
                    result,
                    out failure))
            {
                return false;
            }

            byte[] resultFingerprint =
                ComputeFingerprint(ResultFingerprintDomain, canonicalResult);
            lock (sync)
            {
                if (!entries.TryGetValue(
                        lease.Key,
                        out ReceiptEntry entry) ||
                    entry.State != ActorOperationReceiptState.Reserved ||
                    entry.LeaseId != lease.LeaseId ||
                    entry.ExecutionPhase != ReceiptExecutionPhase.Running)
                {
                    failure = ActorOperationGateFailure.LeaseNotActive;
                    return false;
                }

                entry.State = result.State;
                entry.MutationScope = result.MutationScope;
                entry.CanonicalResult = canonicalResult;
                entry.ResultFingerprint = resultFingerprint;
                entry.ResultingCampaignRevision =
                    result.ResultingCampaignRevision;
                entry.ResultingCharacterRevision =
                    result.ResultingCharacterRevision;
                receipt = ActorOperationReceipt.Create(entry);
            }

            failure = ActorOperationGateFailure.None;
            return true;
        }

        internal bool TryInvokeBoundAndComplete(
            ActorOperationLease lease,
            Func<ActorOperationContext, ActorOperationTerminalResult> callback,
            out ActorOperationReceipt receipt,
            out ActorOperationGateFailure failure)
        {
            receipt = null;
            if (!TryEnterScope(
                    lease,
                    revalidateAuthority: true,
                    out ActorOperationExecutionScope scope,
                    out failure))
            {
                return false;
            }

            try
            {
                ActorOperationTerminalResult result = callback(lease.Context);
                if (!TryComplete(lease, result, out receipt, out failure))
                {
                    MarkIndeterminateWithActiveAncestors(lease);
                    return false;
                }
                return true;
            }
            catch
            {
                MarkIndeterminateWithActiveAncestors(lease);
                throw;
            }
            finally
            {
                scope.Dispose();
            }
        }

        internal void MarkIndeterminate(ActorOperationLease lease)
        {
            if (lease == null)
                return;
            lock (sync)
            {
                if (entries.TryGetValue(
                        lease.Key,
                        out ReceiptEntry entry) &&
                    entry.State == ActorOperationReceiptState.Reserved &&
                    entry.LeaseId == lease.LeaseId)
                {
                    MakeIndeterminate(entry);
                }
            }
        }

        internal void Abandon(ActorOperationLease lease)
        {
            if (authorityResolutionDepth > 0)
            {
                throw new InvalidOperationException(
                    "Actor-operation state cannot be changed by an authority resolver.");
            }
            if (lease == null)
                return;

            lock (sync)
            {
                if (!entries.TryGetValue(
                        lease.Key,
                        out ReceiptEntry entry) ||
                    entry.State != ActorOperationReceiptState.Reserved ||
                    entry.LeaseId != lease.LeaseId)
                {
                    return;
                }

                // Once handler entry has been atomically published, that handler
                // owns terminalization. A concurrent IDisposable cleanup is not
                // cancellation authority and cannot erase its future receipt.
                if (entry.ExecutionPhase == ReceiptExecutionPhase.Running)
                    return;

                MakeIndeterminate(entry);
            }
        }

        internal void MarkIndeterminateWithActiveAncestors(
            ActorOperationLease lease)
        {
            MarkIndeterminate(lease);
            ExecutionFrame frame = currentFrame;
            while (frame != null)
            {
                Interlocked.Exchange(ref frame.Poisoned, 1);
                frame.Gate.MarkIndeterminate(frame.Lease);
                frame = frame.Previous;
            }
        }

        internal bool IsLeaseReserved(ActorOperationLease lease)
        {
            if (lease == null)
                return false;
            lock (sync)
            {
                return entries.TryGetValue(
                           lease.Key,
                           out ReceiptEntry entry) &&
                       entry.State == ActorOperationReceiptState.Reserved &&
                       entry.LeaseId == lease.LeaseId;
            }
        }

        private bool TryClaimExecutionPreparation(
            ActorOperationLease lease,
            out ActorOperationGateFailure failure)
        {
            lock (sync)
            {
                if (lease == null ||
                    !entries.TryGetValue(
                        lease.Key,
                        out ReceiptEntry entry) ||
                    entry.State != ActorOperationReceiptState.Reserved ||
                    entry.LeaseId != lease.LeaseId ||
                    entry.ExecutionPhase != ReceiptExecutionPhase.None)
                {
                    failure = ActorOperationGateFailure.LeaseNotActive;
                    return false;
                }
                entry.ExecutionPhase = ReceiptExecutionPhase.Preparing;
                failure = ActorOperationGateFailure.None;
                return true;
            }
        }

        private bool TryPromoteExecutionToRunning(
            ActorOperationLease lease,
            out ActorOperationGateFailure failure)
        {
            lock (sync)
            {
                if (lease == null ||
                    !entries.TryGetValue(
                        lease.Key,
                        out ReceiptEntry entry) ||
                    entry.State != ActorOperationReceiptState.Reserved ||
                    entry.LeaseId != lease.LeaseId ||
                    entry.ExecutionPhase != ReceiptExecutionPhase.Preparing)
                {
                    failure = ActorOperationGateFailure.LeaseNotActive;
                    return false;
                }
                entry.ExecutionPhase = ReceiptExecutionPhase.Running;
                failure = ActorOperationGateFailure.None;
                return true;
            }
        }

        private void ReleaseUnenteredExecutionClaim(ActorOperationLease lease)
        {
            if (lease == null)
                return;
            lock (sync)
            {
                if (!entries.TryGetValue(
                        lease.Key,
                        out ReceiptEntry entry) ||
                    entry.LeaseId != lease.LeaseId)
                {
                    return;
                }

                if (entry.ExecutionPhase == ReceiptExecutionPhase.Running &&
                    entry.State == ActorOperationReceiptState.Reserved)
                {
                    MakeIndeterminate(entry);
                    return;
                }

                entry.ExecutionPhase = ReceiptExecutionPhase.None;
            }
        }

        private void EndExecutionClaim(ActorOperationLease lease)
        {
            if (lease == null)
                return;
            lock (sync)
            {
                if (!entries.TryGetValue(
                        lease.Key,
                        out ReceiptEntry entry) ||
                    entry.LeaseId != lease.LeaseId)
                {
                    return;
                }

                // Leaving an entered scope without either a terminal receipt or
                // an explicit failure tombstone is itself indeterminate.
                if (entry.State == ActorOperationReceiptState.Reserved)
                {
                    MakeIndeterminate(entry);
                    return;
                }

                entry.ExecutionPhase = ReceiptExecutionPhase.None;
            }
        }

        internal static bool IsAuthorityResolutionActive =>
            authorityResolutionDepth > 0;

        internal static bool HasFingerprintLength(byte[] value)
        {
            return value != null && value.Length == FingerprintBytes;
        }

        internal static bool IsParentAdmissionConsistent(
            ActorOperationMetadata metadata,
            ActorOperationParentAdmission parentAdmission)
        {
            if (metadata == null)
                return false;
            if (!metadata.ParentOperationId.HasValue)
                return parentAdmission == ActorOperationParentAdmission.None;
            return parentAdmission ==
                       ActorOperationParentAdmission.CommittedReceipt ||
                   parentAdmission ==
                       ActorOperationParentAdmission.ActiveExecutionScope;
        }

        /// <summary>
        /// Exhaustive table of the scopes a commit may name. A persistence
        /// adapter which reads the scope as a byte must refuse anything else;
        /// zero and every unassigned value are not a scope.
        /// </summary>
        public static bool IsDefinedMutationScope(
            ActorOperationMutationScope mutationScope)
        {
            switch (mutationScope)
            {
                case ActorOperationMutationScope.Character:
                case ActorOperationMutationScope.Campaign:
                case ActorOperationMutationScope.CampaignAndCharacter:
                case ActorOperationMutationScope.None:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Only a committed result names a scope. Every other state records
        /// no mutation and must carry the default, so a rejection or a
        /// tombstone can never be relabelled as evidence that a head moved.
        /// </summary>
        internal static bool IsMutationScopeConsistent(
            ActorOperationReceiptState state,
            ActorOperationMutationScope mutationScope)
        {
            if (state == ActorOperationReceiptState.Committed)
                return IsDefinedMutationScope(mutationScope);
            return mutationScope == ActorOperationMutationScope.Character;
        }

        /// <summary>
        /// The one relationship between a terminal result's heads and the
        /// heads the operation was authorized against. Completion and import
        /// both call it, so a receipt can never be restored under a looser
        /// rule than the one it was recorded under. The Character rule is
        /// strict since decision D2: the character head advances and the
        /// campaign head stays exactly where it was authorized. Campaign
        /// requires the campaign head to advance and the character head to
        /// stay exactly where it was. CampaignAndCharacter requires both to
        /// advance. A rejection keeps both. Anything else is refused.
        /// </summary>
        internal static bool AreTerminalHeadsConsistent(
            ActorOperationReceiptState state,
            ActorOperationMutationScope mutationScope,
            ulong expectedCampaignRevision,
            ulong expectedCharacterRevision,
            ulong resultingCampaignRevision,
            ulong resultingCharacterRevision)
        {
            if (state == ActorOperationReceiptState.DeterministicallyRejected)
            {
                return mutationScope == ActorOperationMutationScope.Character &&
                       resultingCampaignRevision == expectedCampaignRevision &&
                       resultingCharacterRevision == expectedCharacterRevision;
            }
            if (state != ActorOperationReceiptState.Committed)
                return false;

            switch (mutationScope)
            {
                case ActorOperationMutationScope.Character:
                    return resultingCampaignRevision ==
                               expectedCampaignRevision &&
                           resultingCharacterRevision >
                               expectedCharacterRevision;
                case ActorOperationMutationScope.Campaign:
                    return resultingCampaignRevision >
                               expectedCampaignRevision &&
                           resultingCharacterRevision ==
                               expectedCharacterRevision;
                case ActorOperationMutationScope.CampaignAndCharacter:
                    return resultingCampaignRevision >
                               expectedCampaignRevision &&
                           resultingCharacterRevision >
                               expectedCharacterRevision;
                case ActorOperationMutationScope.None:
                    return resultingCampaignRevision ==
                               expectedCampaignRevision &&
                           resultingCharacterRevision ==
                               expectedCharacterRevision;
                default:
                    return false;
            }
        }

        internal static bool IsValidPersistenceScope(byte[] value)
        {
            if (!HasFingerprintLength(value))
                return false;
            byte aggregate = 0;
            for (int i = 0; i < value.Length; i++)
                aggregate |= value[i];
            return aggregate != 0;
        }

        private bool TryResolveExisting(
            ActorOperationReceiptKey key,
            ActorOperationMetadata metadata,
            byte[] payloadFingerprint,
            out ActorOperationGateDisposition disposition,
            out ActorOperationReceipt receipt,
            out ActorOperationGateFailure failure)
        {
            lock (sync)
            {
                if (!entries.TryGetValue(key, out ReceiptEntry entry))
                {
                    disposition = ActorOperationGateDisposition.Execute;
                    receipt = null;
                    failure = ActorOperationGateFailure.None;
                    return false;
                }

                ResolveExistingUnderLock(
                    entry,
                    metadata,
                    payloadFingerprint,
                    out disposition,
                    out receipt,
                    out failure);
                return true;
            }
        }

        private static bool ResolveExistingUnderLock(
            ReceiptEntry entry,
            ActorOperationMetadata metadata,
            byte[] payloadFingerprint,
            out ActorOperationGateDisposition disposition,
            out ActorOperationReceipt receipt,
            out ActorOperationGateFailure failure)
        {
            receipt = null;
            if (entry.Metadata != metadata ||
                !BytesEqual(entry.PayloadFingerprint, payloadFingerprint))
            {
                disposition = ActorOperationGateDisposition.Conflict;
                failure = ActorOperationGateFailure.ReceiptConflict;
                return false;
            }

            switch (entry.State)
            {
                case ActorOperationReceiptState.Reserved:
                    disposition = ActorOperationGateDisposition.Busy;
                    failure = ActorOperationGateFailure.ReceiptBusy;
                    return false;
                case ActorOperationReceiptState.Committed:
                case ActorOperationReceiptState.DeterministicallyRejected:
                    disposition = ActorOperationGateDisposition.Replay;
                    receipt = ActorOperationReceipt.Create(entry);
                    failure = ActorOperationGateFailure.None;
                    return true;
                case ActorOperationReceiptState.Indeterminate:
                    disposition = ActorOperationGateDisposition.Rejected;
                    receipt = ActorOperationReceipt.Create(entry);
                    failure =
                        ActorOperationGateFailure.ReceiptIndeterminate;
                    return false;
                default:
                    disposition = ActorOperationGateDisposition.Rejected;
                    failure = ActorOperationGateFailure.ReceiptIndeterminate;
                    return false;
            }
        }

        private bool TryResolveAuthorizedParent(
            ActorOperationMetadata metadata,
            out ulong? authorizedParent,
            out ActorOperationParentAdmission parentAdmission,
            out ActorOperationGateFailure failure)
        {
            authorizedParent = null;
            parentAdmission = ActorOperationParentAdmission.None;
            ExecutionFrame frame = currentFrame;
            if (frame != null)
            {
                if (!frame.Gate.IsLeaseReserved(frame.Lease))
                {
                    TaintCurrentThreadStack();
                    failure =
                        ActorOperationGateFailure.ParentContextMismatch;
                    return false;
                }
                if (!object.ReferenceEquals(frame.Gate, this) ||
                    metadata.ActorSteamId !=
                        frame.Context.AuthenticatedActorSteamId ||
                    metadata.SessionEpoch != frame.Context.SessionEpoch ||
                    metadata.ParentOperationId !=
                        (ulong?)frame.Context.OperationId)
                {
                    failure =
                        ActorOperationGateFailure.ParentContextMismatch;
                    return false;
                }

                authorizedParent = frame.Context.OperationId;
                parentAdmission =
                    ActorOperationParentAdmission.ActiveExecutionScope;
                failure = ActorOperationGateFailure.None;
                return true;
            }

            if (!metadata.ParentOperationId.HasValue)
            {
                failure = ActorOperationGateFailure.None;
                return true;
            }

            var parentKey = new ActorOperationReceiptKey(
                metadata.SessionEpoch,
                metadata.ActorSteamId,
                metadata.ParentOperationId.Value);
            lock (sync)
            {
                if (!entries.TryGetValue(
                        parentKey,
                        out ReceiptEntry parent) ||
                    parent.State != ActorOperationReceiptState.Committed)
                {
                    failure =
                        ActorOperationGateFailure.ParentReceiptUnavailable;
                    return false;
                }
            }

            authorizedParent = metadata.ParentOperationId;
            parentAdmission =
                ActorOperationParentAdmission.CommittedReceipt;
            failure = ActorOperationGateFailure.None;
            return true;
        }

        private bool TryValidateEntryParent(
            ActorOperationMetadata metadata,
            out ActorOperationGateFailure failure)
        {
            return TryResolveAuthorizedParent(
                metadata,
                out ulong? _,
                out ActorOperationParentAdmission _,
                out failure);
        }

        private bool TryRevalidateAuthority(
            ActorOperationLease lease,
            out ActorOperationGateFailure failure)
        {
            if (lease == null || lease.Context == null)
            {
                failure = ActorOperationGateFailure.LeaseNotActive;
                return false;
            }
            if (!TryResolveAuthorizedParent(
                    lease.Context.Metadata,
                    out ulong? authorizedParent,
                    out ActorOperationParentAdmission _,
                    out failure))
            {
                return false;
            }

            ActorOperationAuthoritySnapshot authority =
                InvokeAuthorityResolver(
                    lease?.AuthorityResolver,
                    lease.Context.Identity);

            if (authority == null)
            {
                failure = ActorOperationGateFailure.AuthorityUnavailable;
                return false;
            }
            if (!ActorOperationContext.TryCreateAfterReceiptMiss(
                    lease.Context.Identity,
                    authority.CurrentSessionEpoch,
                    authority.CurrentCampaignRevision,
                    authority.CurrentCharacterRevision,
                    authority.ExpectedTriggerIdentity,
                    authorizedParent,
                    out ActorOperationContext _,
                    out ActorOperationFailure _))
            {
                failure = ActorOperationGateFailure.AuthorityRejected;
                return false;
            }

            failure = ActorOperationGateFailure.None;
            return true;
        }

        private bool TryValidateTerminalAuthority(
            ActorOperationLease lease,
            ActorOperationTerminalResult result,
            out ActorOperationGateFailure failure)
        {
            // The producer/trigger was checked immediately before execution. A
            // valid one-shot mutation may consume that producer, so terminal
            // validation deliberately uses only the independently re-read epoch
            // and durable heads from the authority snapshot.
            ActorOperationAuthoritySnapshot authority =
                InvokeAuthorityResolver(
                    lease?.AuthorityResolver,
                    lease?.Context?.Identity);
            if (authority == null)
            {
                failure =
                    ActorOperationGateFailure.TerminalAuthorityUnavailable;
                return false;
            }

            ActorOperationContext context = lease.Context;
            if (authority.CurrentSessionEpoch != context.SessionEpoch)
            {
                failure =
                    ActorOperationGateFailure.TerminalAuthorityMismatch;
                return false;
            }

            ulong expectedCampaignRevision =
                result.State == ActorOperationReceiptState.Committed
                    ? result.ResultingCampaignRevision
                    : context.ExpectedCampaignRevision;
            ulong expectedCharacterRevision =
                result.State == ActorOperationReceiptState.Committed
                    ? result.ResultingCharacterRevision
                    : context.ExpectedCharacterRevision;
            if (authority.CurrentCampaignRevision !=
                    expectedCampaignRevision ||
                authority.CurrentCharacterRevision !=
                    expectedCharacterRevision)
            {
                failure =
                    ActorOperationGateFailure.TerminalAuthorityMismatch;
                return false;
            }

            failure = ActorOperationGateFailure.None;
            return true;
        }

        private bool TryCreateImportedEntry(
            ActorOperationReceipt record,
            out ReceiptEntry entry,
            out ActorOperationGateFailure failure)
        {
            entry = null;
            if (record == null || record.Metadata == null ||
                !IsParentAdmissionConsistent(
                    record.Metadata,
                    record.ParentAdmission) ||
                !IsMutationScopeConsistent(
                    record.State,
                    record.MutationScope) ||
                ActorOperationContract.ValidateMetadataValues(
                    record.Metadata.ActorSteamId,
                    record.Metadata.SessionEpoch,
                    record.Metadata.OperationId,
                    record.Metadata.ParentOperationId,
                    record.Metadata.ExpectedCampaignRevision,
                    record.Metadata.ExpectedCharacterRevision,
                    record.Metadata.TriggerIdentity) !=
                    ActorOperationFailure.None)
            {
                failure = ActorOperationGateFailure.InvalidSnapshot;
                return false;
            }

            byte[] payloadFingerprint = record.GetPayloadFingerprint();
            byte[] canonicalResult = record.GetCanonicalResult();
            byte[] resultFingerprint = record.GetResultFingerprint();
            if (!HasFingerprintLength(payloadFingerprint) ||
                canonicalResult == null ||
                canonicalResult.Length > maximumResultBytes ||
                record.State == ActorOperationReceiptState.Reserved)
            {
                failure = ActorOperationGateFailure.InvalidSnapshot;
                return false;
            }

            if (record.State == ActorOperationReceiptState.Committed ||
                record.State ==
                    ActorOperationReceiptState.DeterministicallyRejected)
            {
                // The same rule which admitted the result when it was first
                // recorded. A stored scope is a claim like any other field:
                // heads which contradict it are refused instead of repaired.
                if (!AreTerminalHeadsConsistent(
                        record.State,
                        record.MutationScope,
                        record.Metadata.ExpectedCampaignRevision,
                        record.Metadata.ExpectedCharacterRevision,
                        record.ResultingCampaignRevision,
                        record.ResultingCharacterRevision) ||
                    !HasFingerprintLength(resultFingerprint) ||
                    !BytesEqual(
                        resultFingerprint,
                        ComputeFingerprint(
                            ResultFingerprintDomain,
                            canonicalResult)))
                {
                    failure = ActorOperationGateFailure.InvalidSnapshot;
                    return false;
                }
            }
            else if (record.State == ActorOperationReceiptState.Indeterminate)
            {
                if (canonicalResult.Length != 0 ||
                    resultFingerprint != null ||
                    record.ResultingCampaignRevision != 0UL ||
                    record.ResultingCharacterRevision != 0UL)
                {
                    failure = ActorOperationGateFailure.InvalidSnapshot;
                    return false;
                }
            }
            else
            {
                failure = ActorOperationGateFailure.InvalidSnapshot;
                return false;
            }

            entry = new ReceiptEntry
            {
                Key = KeyFor(record.Metadata),
                Metadata = record.Metadata,
                ParentAdmission = record.ParentAdmission,
                PayloadFingerprint = payloadFingerprint,
                State = record.State,
                MutationScope = record.MutationScope,
                LeaseId = 0L,
                CanonicalResult = canonicalResult,
                ResultFingerprint = resultFingerprint,
                ResultingCampaignRevision =
                    record.ResultingCampaignRevision,
                ResultingCharacterRevision =
                    record.ResultingCharacterRevision
            };
            failure = ActorOperationGateFailure.None;
            return true;
        }

        private static bool TryValidateParentGraph(
            Dictionary<ActorOperationReceiptKey, ReceiptEntry> records,
            out ActorOperationGateFailure failure)
        {
            var visitState =
                new Dictionary<ActorOperationReceiptKey, byte>(
                    records.Count);
            foreach (ActorOperationReceiptKey start in records.Keys)
            {
                if (visitState.TryGetValue(start, out byte completed) &&
                    completed == 2)
                {
                    continue;
                }

                var chain = new List<ActorOperationReceiptKey>();
                ActorOperationReceiptKey cursor = start;
                while (true)
                {
                    if (visitState.TryGetValue(cursor, out byte state))
                    {
                        if (state == 1)
                        {
                            failure =
                                ActorOperationGateFailure.InvalidParentGraph;
                            return false;
                        }
                        break;
                    }

                    visitState[cursor] = 1;
                    chain.Add(cursor);
                    ReceiptEntry entry = records[cursor];
                    if (!entry.Metadata.ParentOperationId.HasValue)
                    {
                        if (entry.ParentAdmission !=
                            ActorOperationParentAdmission.None)
                        {
                            failure =
                                ActorOperationGateFailure.InvalidParentGraph;
                            return false;
                        }
                        break;
                    }

                    if (entry.ParentAdmission !=
                            ActorOperationParentAdmission.CommittedReceipt &&
                        entry.ParentAdmission !=
                            ActorOperationParentAdmission.ActiveExecutionScope)
                    {
                        failure =
                            ActorOperationGateFailure.InvalidParentGraph;
                        return false;
                    }

                    var parentKey = new ActorOperationReceiptKey(
                        entry.Key.SessionEpoch,
                        entry.Key.ActorSteamId,
                        entry.Metadata.ParentOperationId.Value);
                    if (!records.TryGetValue(
                            parentKey,
                            out ReceiptEntry parent) ||
                        (entry.ParentAdmission ==
                             ActorOperationParentAdmission.CommittedReceipt &&
                         parent.State != ActorOperationReceiptState.Committed) ||
                        (entry.ParentAdmission ==
                             ActorOperationParentAdmission.ActiveExecutionScope &&
                         entry.State == ActorOperationReceiptState.Committed &&
                         parent.State ==
                             ActorOperationReceiptState.DeterministicallyRejected))
                    {
                        failure =
                            ActorOperationGateFailure.InvalidParentGraph;
                        return false;
                    }

                    cursor = parentKey;
                }

                for (int i = 0; i < chain.Count; i++)
                    visitState[chain[i]] = 2;
            }

            failure = ActorOperationGateFailure.None;
            return true;
        }

        private long NextLeaseIdUnderLock()
        {
            nextLeaseId++;
            if (nextLeaseId <= 0L)
                nextLeaseId = 1L;
            return nextLeaseId;
        }

        private int GetActorReceiptCountUnderLock(ulong actorSteamId)
        {
            return actorReceiptCounts.TryGetValue(
                actorSteamId,
                out int count)
                ? count
                : 0;
        }

        private void IncrementActorReceiptCountUnderLock(ulong actorSteamId)
        {
            actorReceiptCounts[actorSteamId] =
                GetActorReceiptCountUnderLock(actorSteamId) + 1;
        }

        private static ActorOperationReceiptKey KeyFor(
            ActorOperationMetadata metadata)
        {
            return new ActorOperationReceiptKey(
                metadata.SessionEpoch,
                metadata.ActorSteamId,
                metadata.OperationId);
        }

        private static void MakeIndeterminate(ReceiptEntry entry)
        {
            entry.State = ActorOperationReceiptState.Indeterminate;
            entry.MutationScope = ActorOperationMutationScope.Character;
            entry.ExecutionPhase = ReceiptExecutionPhase.None;
            entry.CanonicalResult = new byte[0];
            entry.ResultFingerprint = null;
            entry.ResultingCampaignRevision = 0UL;
            entry.ResultingCharacterRevision = 0UL;
        }

        private static void TaintCurrentThreadStack()
        {
            ExecutionFrame frame = currentFrame;
            while (frame != null)
            {
                Interlocked.Exchange(ref frame.Poisoned, 1);
                frame.Gate.MarkIndeterminate(frame.Lease);
                frame = frame.Previous;
            }
        }

        private static ActorOperationAuthoritySnapshot
            InvokeAuthorityResolver(
                Func<ActorOperationIdentityContext,
                    ActorOperationAuthoritySnapshot> resolver,
                ActorOperationIdentityContext identity)
        {
            if (resolver == null || identity == null)
                return null;

            authorityResolutionDepth++;
            try
            {
                return resolver(identity);
            }
            finally
            {
                authorityResolutionDepth--;
            }
        }

        /// <summary>
        /// Serialize the revalidation, synchronous handler, and receipt commit
        /// across this gate. Campaign mutations can be mixed with actor-owned
        /// mutations, so actor-only locking is insufficient. Same-thread nested
        /// child operations are allowed; another thread fails closed and may
        /// retry its still-reserved lease after the active operation completes.
        /// </summary>
        private bool TryAcquireExecution(
            out ActorOperationGateFailure failure)
        {
            int threadId = Thread.CurrentThread.ManagedThreadId;
            lock (sync)
            {
                if (executionDepth == 0)
                {
                    executionOwnerThreadId = threadId;
                    executionDepth = 1;
                    failure = ActorOperationGateFailure.None;
                    return true;
                }
                if (executionOwnerThreadId == threadId)
                {
                    executionDepth++;
                    failure = ActorOperationGateFailure.None;
                    return true;
                }
            }

            failure = ActorOperationGateFailure.ExecutionBusy;
            return false;
        }

        private void ReleaseExecution()
        {
            int threadId = Thread.CurrentThread.ManagedThreadId;
            lock (sync)
            {
                if (executionDepth <= 0 ||
                    executionOwnerThreadId != threadId)
                {
                    return;
                }

                executionDepth--;
                if (executionDepth == 0)
                    executionOwnerThreadId = 0;
            }
        }

        private static void ReleaseFrameExecution(ExecutionFrame frame)
        {
            if (frame != null &&
                Interlocked.Exchange(ref frame.ExecutionClaimed, 0) == 1)
            {
                frame.Gate.ReleaseExecution();
            }
        }

        private static byte[] ComputeFingerprint(
            byte[] domain,
            byte[] canonicalBytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                sha.TransformBlock(
                    domain,
                    0,
                    domain.Length,
                    domain,
                    0);
                sha.TransformFinalBlock(
                    canonicalBytes,
                    0,
                    canonicalBytes.Length);
                return sha.Hash;
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (object.ReferenceEquals(left, right))
                return true;
            if (left == null || right == null || left.Length != right.Length)
                return false;

            int difference = 0;
            for (int i = 0; i < left.Length; i++)
                difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
