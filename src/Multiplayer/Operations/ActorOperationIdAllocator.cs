namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Stable, bounded reasons an operation-ID allocator could not be created
    /// or could not issue an ID. They carry no peer-controlled text.
    /// </summary>
    public enum ActorOperationIdAllocatorFailure : byte
    {
        None = 0,
        InvalidSessionEpoch,
        InvalidActor,
        Exhausted
    }

    /// <summary>
    /// The one source of operation IDs for one actor inside one application
    /// session epoch. The host keys every receipt by epoch, actor and
    /// operation ID, and a result names only that key and the payload, so two
    /// commands of one actor must never share an ID inside an epoch: the
    /// second would be answered with the first one's receipt. Feature-local
    /// counters cannot guarantee that across features, which is why every
    /// lane that sends a host command takes its ID from this one allocator
    /// instead of keeping its own.
    ///
    /// IDs are issued in strictly increasing order starting at one and are
    /// never reused or handed back. Zero stays the absent value. The value
    /// ulong.MaxValue is never issued, so a consumer may add one to any
    /// issued ID without overflow. An allocator belongs to its epoch: a new
    /// epoch needs a new allocator, and nothing here can rebind one.
    /// </summary>
    public sealed class ActorOperationIdAllocator
    {
        /// <summary>The highest ID that can ever be issued.</summary>
        public const ulong MaximumOperationId = ulong.MaxValue - 1UL;

        private readonly ulong sessionEpoch;
        private readonly ulong actorSteamId;
        private ulong lastIssued;

        private ActorOperationIdAllocator(
            ulong sessionEpoch,
            ulong actorSteamId,
            ulong lastIssued)
        {
            this.sessionEpoch = sessionEpoch;
            this.actorSteamId = actorSteamId;
            this.lastIssued = lastIssued;
        }

        public ulong SessionEpoch => sessionEpoch;
        public ulong ActorSteamId => actorSteamId;

        /// <summary>The ID issued most recently, or zero before the first.</summary>
        public ulong LastIssuedOperationId => lastIssued;

        /// <summary>
        /// True once every ID has been issued. It never becomes false again:
        /// the only way on is a new epoch with a new allocator.
        /// </summary>
        public bool IsExhausted => lastIssued >= MaximumOperationId;

        /// <summary>
        /// Create the allocator for an actor that has sent no command in this
        /// epoch yet. The first ID issued is one.
        /// </summary>
        public static bool TryCreate(
            ulong sessionEpoch,
            ulong actorSteamId,
            out ActorOperationIdAllocator allocator,
            out ActorOperationIdAllocatorFailure failure)
        {
            return TryResume(
                sessionEpoch,
                actorSteamId,
                0UL,
                out allocator,
                out failure);
        }

        /// <summary>
        /// Create the allocator for an actor that already used operation IDs
        /// in this epoch, for example after leaving and rejoining a session
        /// whose host kept its epoch. The first ID issued is the one after
        /// highestUsedOperationId. Starting again at one in that situation
        /// would reuse IDs the host still holds receipts for. The value has
        /// to come from a source that outlived the old allocator; nothing in
        /// this class can recover it.
        /// </summary>
        public static bool TryResume(
            ulong sessionEpoch,
            ulong actorSteamId,
            ulong highestUsedOperationId,
            out ActorOperationIdAllocator allocator,
            out ActorOperationIdAllocatorFailure failure)
        {
            allocator = null;
            if (sessionEpoch == 0UL)
            {
                failure = ActorOperationIdAllocatorFailure.InvalidSessionEpoch;
                return false;
            }
            if (actorSteamId == 0UL)
            {
                failure = ActorOperationIdAllocatorFailure.InvalidActor;
                return false;
            }

            // ulong.MaxValue was never issued, so it is clamped instead of
            // refused: the result is an allocator that is already exhausted.
            ulong resumed = highestUsedOperationId > MaximumOperationId
                ? MaximumOperationId
                : highestUsedOperationId;
            allocator = new ActorOperationIdAllocator(
                sessionEpoch,
                actorSteamId,
                resumed);
            failure = ActorOperationIdAllocatorFailure.None;
            return true;
        }

        /// <summary>
        /// Issue the next ID. False, with zero, once the range is used up:
        /// the allocator never wraps, because a wrapped ID would collide
        /// with a receipt the host already holds for this epoch.
        /// </summary>
        public bool TryNext(out ulong operationId)
        {
            return TryNext(
                out operationId,
                out ActorOperationIdAllocatorFailure _);
        }

        public bool TryNext(
            out ulong operationId,
            out ActorOperationIdAllocatorFailure failure)
        {
            if (lastIssued >= MaximumOperationId)
            {
                operationId = 0UL;
                failure = ActorOperationIdAllocatorFailure.Exhausted;
                return false;
            }

            lastIssued++;
            operationId = lastIssued;
            failure = ActorOperationIdAllocatorFailure.None;
            return true;
        }

        public static string GetDiagnosticCode(
            ActorOperationIdAllocatorFailure failure)
        {
            switch (failure)
            {
                case ActorOperationIdAllocatorFailure.None:
                    return "actor_operation_id.ok";
                case ActorOperationIdAllocatorFailure.InvalidSessionEpoch:
                    return "actor_operation_id.invalid_session_epoch";
                case ActorOperationIdAllocatorFailure.InvalidActor:
                    return "actor_operation_id.invalid_actor";
                case ActorOperationIdAllocatorFailure.Exhausted:
                    return "actor_operation_id.exhausted";
                default:
                    return "actor_operation_id.unknown";
            }
        }
    }
}
