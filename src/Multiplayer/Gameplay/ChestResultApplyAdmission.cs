namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What a receiving client may do with one host-authored chest result.</summary>
    internal enum ChestResultApplyVerdict : byte
    {
        /// <summary>The result is not admissible: stop before any native mutation.</summary>
        Refuse = 0,

        /// <summary>Apply the shared chest entry only; touch no personal state.</summary>
        ApplyShared = 1,

        /// <summary>Apply the shared chest entry and the local actor's personal settlement.</summary>
        ApplySharedAndPersonal = 2
    }

    /// <summary>
    /// Closed refusal reasons. They never contain peer-controlled text. Each one
    /// means the frame is not authenticated as the host's answer to a pending
    /// move of this client, so none of them settles anything: the pending move
    /// is left as it is (see <c>HandleChestMoveResult</c>). A new reason must
    /// state its settlement in the handler scenarios before it can ship.
    /// </summary>
    internal enum ChestResultApplyFailure : byte
    {
        None = 0,
        LeaseNotCurrent,
        SenderNotAuthenticatedHost,
        InvalidActor
    }

    /// <summary>
    /// Receiver-side admission for a host-authored chest move result.
    /// <para>
    /// A receiving client is not the producer: the shared chest update is a
    /// host-authored campaign-state result, and the client's permission to apply
    /// it is its authenticated membership in the exact current attempt, not host
    /// authority.
    /// Building <c>ItemProducerOperationAuthority</c> from the client's session
    /// would reject a legitimate shared update, so producer authorization stays on
    /// the host and this gate answers only "may I apply, and how far".
    /// </para>
    /// <para>
    /// A result concerning another player still updates the shared chest, because
    /// the chest is campaign state. Personal-state effects — the optimistic
    /// personal delta rollback, the personal checkpoint, the pending-operation
    /// bookkeeping — belong to the actor they describe and are therefore granted
    /// only when the result targets the authenticating local actor.
    /// </para>
    /// </summary>
    internal static class ChestResultApplyAdmission
    {
        /// <summary>
        /// Decides how far this client may apply one result.
        /// <paramref name="leaseCurrent"/> must be the passive currentness of the
        /// exact accepted host attempt; <paramref name="senderIsAuthenticatedHost"/>
        /// must be the authenticated transport sender compared with the current
        /// host of that attempt, never a payload field.
        /// </summary>
        internal static ChestResultApplyVerdict Decide(
            bool leaseCurrent,
            bool senderIsAuthenticatedHost,
            ulong resultTargetSteamId,
            ulong localActorSteamId,
            out ChestResultApplyFailure failure)
        {
            failure = ChestResultApplyFailure.None;
            if (!leaseCurrent)
            {
                failure = ChestResultApplyFailure.LeaseNotCurrent;
                return ChestResultApplyVerdict.Refuse;
            }
            if (!senderIsAuthenticatedHost)
            {
                failure = ChestResultApplyFailure.SenderNotAuthenticatedHost;
                return ChestResultApplyVerdict.Refuse;
            }
            if (localActorSteamId == 0UL)
            {
                failure = ChestResultApplyFailure.InvalidActor;
                return ChestResultApplyVerdict.Refuse;
            }

            // Another actor's result is still a host-authored shared chest update.
            // It never authorizes this client's personal state.
            if (resultTargetSteamId == 0UL ||
                resultTargetSteamId != localActorSteamId)
                return ChestResultApplyVerdict.ApplyShared;
            return ChestResultApplyVerdict.ApplySharedAndPersonal;
        }

        /// <summary>Short token for logs.</summary>
        internal static string Describe(ChestResultApplyFailure failure)
        {
            switch (failure)
            {
                case ChestResultApplyFailure.None: return "none";
                case ChestResultApplyFailure.LeaseNotCurrent: return "lease_not_current";
                case ChestResultApplyFailure.SenderNotAuthenticatedHost:
                    return "sender_not_authenticated_host";
                case ChestResultApplyFailure.InvalidActor: return "invalid_actor";
                default: return "unknown";
            }
        }
    }
}
