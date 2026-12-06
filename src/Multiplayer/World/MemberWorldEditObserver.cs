using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's observation of a member's destroy or replacement (product
    /// decision of 2026-10-28: observe first). It never changes whether the
    /// edit applies; it only writes <see cref="MemberWorldEditObservation"/>'s
    /// line for an edit outside the member's reach, at most
    /// <see cref="MemberWorldEditObservation.MaxObservationsPerSession"/> times
    /// per sync session, then one line saying the budget is spent. Once it is
    /// spent the host does not look at further edits at all.
    /// </summary>
    internal static class MemberWorldEditObserver
    {
        private static int writtenThisSession;
        // The peers whose destroy outside reach was already noted this session. A peer's
        // first such destroy is written; its later ones are applied and not written again.
        private static readonly HashSet<ulong> notedDestroyPeers = new HashSet<ulong>();
        private const int MaxNotedDestroyPeers = 64;

        /// <summary>Starts a new sync session's budget.</summary>
        internal static void Reset()
        {
            writtenThisSession = 0;
            notedDestroyPeers.Clear();
        }

        /// <summary>
        /// Notes a member's destroy of <paramref name="target"/>, just before
        /// the host destroys it. Once per peer per session, and only when the
        /// destroy is outside the reach of the member's avatar; the destroy
        /// applies either way.
        /// </summary>
        internal static void ObserveDestroy(CSteamID senderID, WorldGameObject target)
        {
            ulong peer = senderID.m_SteamID;
            if (notedDestroyPeers.Contains(peer) || notedDestroyPeers.Count >= MaxNotedDestroyPeers)
                return;
            string line = Capture(MemberWorldEditObservation.Destroy, senderID, target);
            if (line == null) return;
            notedDestroyPeers.Add(peer);
            Write(line);
        }

        /// <summary>
        /// The note on a member's replacement, taken before the replacement is
        /// applied, because applying it moves the object, and written with
        /// <see cref="Write"/> only once it has applied. The target is the
        /// object the replacement overwrites: the new id's, else the old id's.
        /// </summary>
        internal static string CaptureReplacement(
            CSteamID senderID,
            long newUniqueId,
            long oldUniqueId)
        {
            if (MemberWorldEditObservation.IsSpent(writtenThisSession))
                return null;

            WorldGameObject target;
            try
            {
                target = WorldMap.GetWorldGameObjectByUniqueId(newUniqueId, false) ??
                    WorldMap.GetWorldGameObjectByUniqueId(oldUniqueId, false);
            }
            catch
            {
                return null;
            }
            return Capture(MemberWorldEditObservation.Replacement, senderID, target);
        }

        /// <summary>Writes a captured note within the session's budget.</summary>
        internal static void Write(string line)
        {
            try
            {
                if (line == null ||
                    !MemberWorldEditObservation.TryTake(ref writtenThisSession))
                {
                    return;
                }
                CoopMod.Logger.LogWarning("[WorldEdit] " + line);
                if (MemberWorldEditObservation.IsSpent(writtenThisSession))
                {
                    CoopMod.Logger.LogWarning(
                        "[WorldEdit] " + MemberWorldEditObservation.BudgetSpent);
                }
            }
            catch
            {
                // An observation must never stop the edit it describes.
            }
        }

        // The reach facts are taken the way the host-executed interaction takes
        // them: the sender's avatar as the host sees it, both positions in the
        // plane, the interaction range and the zones. A player is not a world
        // edit target. An avatar the host cannot find, or a lookup that fails,
        // leaves the facts unplaced, which is still noted.
        private static string Capture(string edit, CSteamID senderID, WorldGameObject target)
        {
            try
            {
                if (target == null || target.is_player ||
                    MemberWorldEditObservation.IsSpent(writtenThisSession))
                {
                    return null;
                }

                string targetZone = null;
                InteractionAdmissionFacts facts = default(InteractionAdmissionFacts);
                try
                {
                    targetZone = target.GetMyWorldZoneId();
                    WorldGameObject actor = OnlineCoopManager.Instance
                        ?.GetRemotePlayerComponent(senderID)?.wgo;
                    if (actor != null)
                    {
                        Vector3 actorPosition = actor.transform.position;
                        Vector3 targetPosition = target.transform.position;
                        facts = new InteractionAdmissionFacts(
                            true,
                            actorPosition.x,
                            actorPosition.y,
                            targetPosition.x,
                            targetPosition.y,
                            InteractionAdmissionPolicy.DefaultMaximumRange,
                            string.Equals(
                                actor.GetMyWorldZoneId() ?? "",
                                targetZone ?? "",
                                StringComparison.Ordinal));
                    }
                }
                catch
                {
                    facts = default(InteractionAdmissionFacts);
                }

                return MemberWorldEditObservation.Describe(
                    edit, senderID.m_SteamID, facts, target.obj_id, targetZone);
            }
            catch
            {
                return null;
            }
        }
    }
}
