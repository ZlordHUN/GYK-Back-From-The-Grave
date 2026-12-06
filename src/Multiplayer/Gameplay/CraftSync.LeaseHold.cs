using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The craft lease lane's save-cut parts that stay in CraftSync: the ask preparer (PrepareLeaseAsk), which refuses a
    // member whose station lease may still move its items, and the lane's refusal texts. The held lease requests moved
    // to the host command route's composition (HostCommandLeaseHold, decision AK).
    public partial class CraftSync
    {
        // The ask preparer's lane name. The settle lane keeps its own.
        private const string LeaseAskLane = "craft.lease";

        private SaveCutAskRegistration leaseAskRegistration;

        // A chosen bound, not a measured time. A member's ClientLease runs from the moment it receives the grant, so it
        // can outlive the host's expiry of the same grant by the transit time of that grant. This bound covers that
        // longer copy; its size is a design choice and is not measured.
        private const float LeaseAskMarginSeconds = 2f;

        private const string LeaseInUseRefusal = "a craft lease is in use";
        private const string LeaseStillRunningRefusal = "a craft lease is still running on its game";
        private const string LeaseJustReleasedRefusal = "a craft lease was just released";
        private const string ItemBoundaryHeldRefusal = "an item boundary is still held for its game";

        // The station, the craft and the requested recipe of one lease request, resolved on the host. Used at admission
        // and again at replay, so a replay judges the world as it is then.
        private bool TryResolveLeaseRequest(CraftSnapshotContext context, CraftStateEntry identity, string craftId,
            out WorldGameObject wgo, out CraftComponent craft, out CraftEventTarget target,
            out CraftDefinition requestedCraft)
        {
            requestedCraft = null;
            if (!TryResolveCraftEventTarget(context, identity, out wgo, out craft, out target)) return false;
            var balance = GameBalance.me;
            if (!EventIsCurrent(context, target)) return false;
            requestedCraft = string.IsNullOrEmpty(craftId) ? null : balance?.GetDataOrNull<CraftDefinition>(craftId);
            return EventIsCurrent(context, target) && ReferenceEquals(GameBalance.me, balance) &&
                   (requestedCraft == null || requestedCraft.id == craftId);
        }

        /// <summary>
        /// The ask preparer of the craft lease lane. Refuses a member whose station lease may still move its items
        /// without a new host decision: a live grant, a grant past its expiry while the member's copy may still run
        /// (up to <see cref="LeaseAskMarginSeconds"/>), an item boundary the host keeps for it, or a lease it released
        /// within the window its own game keeps working in (<see cref="LocalAuthorityReleaseSeconds"/>, counted from
        /// the host's receipt of the release). A held request is not refused: it is decided after the round, so its
        /// effects fall after the save cut. Mutates nothing. A live grant says <see cref="SaveAskBlock.StationInUse"/>
        /// (the member works at a station); every other refusal says <see cref="SaveAskBlock.CraftSettling"/> (a lease that
        /// has only just ended).
        /// </summary>
        private bool PrepareLeaseAsk(ulong memberSteamId, out string refusal, out SaveAskBlock block)
        {
            refusal = null;
            block = SaveAskBlock.None;
            float now = Time.realtimeSinceStartup;
            foreach (KeyValuePair<long, ulong> grant in remoteCraftAuthority)
            {
                if (grant.Value != memberSteamId) continue;
                if (!remoteCraftAuthorityExpiresAt.TryGetValue(grant.Key, out float expiresAt) || now < expiresAt)
                {
                    refusal = LeaseInUseRefusal;
                    block = SaveAskBlock.StationInUse;
                    return false;
                }
                if (now < expiresAt + LeaseAskMarginSeconds)
                {
                    refusal = LeaseStillRunningRefusal;
                    block = SaveAskBlock.CraftSettling;
                    return false;
                }
            }
            foreach (KeyValuePair<long, ReleasedRemoteLease> pair in recentlyReleasedRemoteLeases)
            {
                ReleasedRemoteLease released = pair.Value;
                if (released == null || released.OwnerSteamId != memberSteamId) continue;
                if (released.AfterCompletion)
                {
                    if (now <= released.ExpiresAt)
                    {
                        refusal = ItemBoundaryHeldRefusal;
                        block = SaveAskBlock.CraftSettling;
                        return false;
                    }
                }
                else if (released.ByExpiry)
                {
                    if (now < released.ReleasedAt + LeaseAskMarginSeconds)
                    {
                        refusal = LeaseStillRunningRefusal;
                        block = SaveAskBlock.CraftSettling;
                        return false;
                    }
                }
                else if (now < released.ReleasedAt + LocalAuthorityReleaseSeconds)
                {
                    refusal = LeaseJustReleasedRefusal;
                    block = SaveAskBlock.CraftSettling;
                    return false;
                }
            }
            return true;
        }
    }
}
