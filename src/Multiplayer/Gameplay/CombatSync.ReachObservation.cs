using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The host's reach observation for combat receives (observe only). When
    // the host takes a hit reaction, an HP entry or a death claim, it measures
    // the sender's avatar, as the host sees it, against the target. A distance
    // beyond CombatReachObservation.MaximumRange, or a non-finite position,
    // writes one line. Nothing here refuses a frame or changes what the caller
    // does next; every entry point returns void. A drop claim is not observed
    // here: decision W-D4 enforces its bound in CombatSync.DropClaims.cs.
    //
    // A melee hit on a shared mob is measured too, and the measurement is kept (P2D-S9): the host places the
    // sender's avatar for each hit its arbitration applies, writes one line when the hit is beyond the bound,
    // and counts every applied hit in a bounded per-peer calibration that is written as one line when the
    // peer is released and when the sync session ends. The arbitration reads none of it: no hit, HP or
    // death changes, and a far hit lands as before.
    public partial class CombatSync
    {
        // Lines written per peer this session, keyed by the peer's Steam ID.
        // Released when the peer departs (OnPeerSequencesForgotten) and
        // cleared with the session (OnSyncEnabled and OnSyncDisabled).
        private readonly Dictionary<ulong, int> combatReachLines = new Dictionary<ulong, int>();

        // The shared hits the host measured this session, one record per peer, at most
        // CombatReachObservation.MaximumPeers peers. Written out and removed when the peer is released
        // (ForgetCombatReachPeer) and at the session end (EndCombatReachCalibration), which also restarts the
        // summary line count that caps those lines.
        private readonly Dictionary<ulong, CombatReachCalibration> combatReachCalibration =
            new Dictionary<ulong, CombatReachCalibration>();
        private int combatReachSummaryLines;

        // A hit reaction, an HP entry or a death claim whose target is a world
        // object. Players are not observed here; their reach is the native one.
        private void ObserveWgoReach(CombatReachKind kind, CSteamID sender, WorldGameObject target)
        {
            try
            {
                if (!IsHost || target == null || target.is_player)
                    return;
                ObserveCombatReach(kind, sender, target.unique_id, target.obj_id, target.transform.position);
            }
            catch
            {
                // An observation must never stop the receive it describes.
            }
        }

        // Decision W-D4: where the host places a claimant, as the host sees it. An explicit actor (the host's own
        // avatar) is used as given; otherwise the remote player's avatar. The request's claimed position is never
        // read. False when the host cannot place the avatar, which the caller treats as out of reach.
        private bool TryGetClaimantPlane(ulong requester, WorldGameObject actor, out float x, out float y)
        {
            x = 0f;
            y = 0f;
            try
            {
                WorldGameObject placed = actor ?? OnlineCoopManager.Instance?.GetRemotePlayerComponent(new CSteamID(requester))?.wgo;
                if (placed == null)
                    return false;
                Vector3 position = placed.transform.position;
                x = position.x;
                y = position.y;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // One bounded line for a drop claim the host refused as out of reach. It shares the per-peer budget of the
        // combat observations, so a peer cannot turn refusals into a log flood.
        private void LogDropClaimOutOfReach(ulong requester)
        {
            try
            {
                if (!CombatReachLog.TryTake(combatReachLines, requester))
                    return;
                CoopMod.Logger.LogWarning("[DropClaim] Refused a drop claim from sender " +
                    requester.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    " beyond the reach bound (" + CombatReachObservation.MaximumRange.ToString("F0",
                        System.Globalization.CultureInfo.InvariantCulture) + " units); nothing changed.");
            }
            catch
            {
                // A log line must never change the refusal it describes.
            }
        }

        private void ObserveCombatReach(
            CombatReachKind kind,
            CSteamID sender,
            long targetUniqueId,
            string targetObjId,
            Vector3 targetPosition)
        {
            WorldGameObject actor = OnlineCoopManager.Instance?.GetRemotePlayerComponent(sender)?.wgo;
            if (actor == null)
                return;

            Vector3 actorPosition = actor.transform.position;
            CombatReachVerdict verdict = CombatReachObservation.Measure(
                true,
                actorPosition.x,
                actorPosition.y,
                targetPosition.x,
                targetPosition.y,
                out double distance);
            if (!CombatReachObservation.ShouldRecord(verdict))
                return;
            if (!CombatReachLog.TryTake(combatReachLines, sender.m_SteamID))
                return;

            CoopMod.Logger.LogWarning("[CombatReach] " + CombatReachObservation.Describe(
                kind,
                sender.m_SteamID,
                targetUniqueId,
                targetObjId,
                verdict,
                distance));
        }

        // One shared hit that the host's arbitration applied (P2D-S9). The positions are the host's own measurement
        // (PlaceSharedHit); an unplaced hit is counted as unplaced. Only an applied hit counts: a duplicate, a refused
        // claim or a stale incarnation is not a sample, so a resend cannot count twice. The call comes after the model
        // decided and before anything else that could run game code, and it returns nothing, so it cannot change
        // the answer.
        private void ObserveSharedHit(WorldGameObject target, HitIntent hit, HitResult result)
        {
            try
            {
                if (!IsHost || target == null || result.Verdict != HitVerdict.Applied)
                    return;
                CombatReachVerdict verdict = CombatReachObservation.Measure(
                    hit.PositionsMeasured,
                    hit.AttackerX,
                    hit.AttackerY,
                    hit.TargetX,
                    hit.TargetY,
                    out double distance);
                CombatReachCalibrations.TryRecord(combatReachCalibration, hit.Attacker, verdict, distance);
                if (!CombatReachObservation.ShouldRecord(verdict))
                    return;
                if (!CombatReachLog.TryTake(combatReachLines, hit.Attacker))
                    return;

                CoopMod.Logger.LogWarning("[CombatReach] " + CombatReachObservation.Describe(
                    CombatReachKind.SharedHit,
                    hit.Attacker,
                    target.unique_id,
                    target.obj_id,
                    verdict,
                    distance));
            }
            catch
            {
                // An observation must never stop the hit it describes.
            }
        }

        // Writes one peer's calibration as one line. At most CombatReachCalibrations.MaximumSummaryLines
        // lines a session, so a peer that keeps rejoining cannot turn its releases into a log flood.
        private void WriteCombatReachSummary(ulong peerSteamId, CombatReachCalibration record)
        {
            try
            {
                if (record == null || combatReachSummaryLines >= CombatReachCalibrations.MaximumSummaryLines)
                    return;
                combatReachSummaryLines++;
                CoopMod.Logger.LogInfo("[CombatReach] " + CombatReachCalibrations.Describe(peerSteamId, record));
            }
            catch
            {
                // A log line must never stop a release.
            }
        }

        // The session end, from OnSyncEnabled and OnSyncDisabled: every peer still holding a record writes its
        // line, in ascending Steam ID order, and the table and the line count start again.
        private void EndCombatReachCalibration()
        {
            try
            {
                if (combatReachCalibration.Count > 0)
                {
                    var peers = new List<ulong>(combatReachCalibration.Keys);
                    peers.Sort();
                    foreach (ulong peer in peers)
                        WriteCombatReachSummary(peer, combatReachCalibration[peer]);
                }
            }
            catch
            {
                // A log line must never stop the session boundary.
            }
            finally
            {
                combatReachCalibration.Clear();
                combatReachSummaryLines = 0;
            }
        }

        // The peer-release hook. Called from OnPeerSequencesForgotten, for a
        // peer that left or was declared lost. The peer's line budget is released, and its shared-hit
        // calibration is written and removed.
        private void ForgetCombatReachPeer(ulong peerSteamId)
        {
            CombatReachLog.Forget(combatReachLines, peerSteamId);
            if (CombatReachCalibrations.TryRelease(combatReachCalibration, peerSteamId, out CombatReachCalibration record))
                WriteCombatReachSummary(peerSteamId, record);
        }
    }
}
