using System;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        // This game's own claims, one per object state. A claim lives until
        // the object is destroyed or replaced, the sync is disabled or the
        // world changes; the store is bounded.
        private readonly LocalDeathClaimStore localDeathClaims =
            new LocalDeathClaimStore(DeathClaimPolicy.MaxRecords);

        // The local game claims a death before its zero-health activity runs.
        // False without a Steam identity (the tie order needs one) or a valid
        // object state, and for an object state this game already claimed, so
        // a repeated activity announces nothing again.
        internal bool TryBeginLocalDeathClaim(WorldGameObject wgo)
        {
            if (wgo == null || wgo.is_player || LocalSteamId() == 0UL)
                return false;
            RefreshRemoteDeathWorld();
            return localDeathClaims.TryBegin(wgo.unique_id, wgo.obj_id);
        }

        // The claimants of the object states this game has admitted a claim for.
        // It lives and is released with the other death stores.
        private readonly IncomingDeathClaimStore incomingDeathClaims =
            new IncomingDeathClaimStore(DeathClaimPolicy.MaxRecords);

        // A refused claim logs at most this many warnings while the world lasts, so
        // a peer sending them cannot turn the refusals into a log flood. An
        // ordinary late frame (an object this game no longer has) is not counted.
        private const int MaxRefusedDeathClaimWarnings = 16;
        private int refusedDeathClaimWarnings;

        private void ResetDeathClaimAdmissionWarnings() => refusedDeathClaimWarnings = 0;

        // Judges one incoming death claim before the tie order or the
        // presentation sees it: who may claim, which target, once (see
        // DeathClaimAdmissionPolicy). True when the claim goes on. A refusal
        // zeroes, marks, records and suppresses nothing, and logs. The caller
        // reads the lobby for the claimant; this method reads only the object.
        internal bool AdmitIncomingDeathClaim(
            WorldGameObject wgo,
            long uniqueId,
            string objId,
            ulong claimant,
            bool claimantAdmitted)
        {
            RefreshRemoteDeathWorld();
            bool exists = wgo != null;
            bool isPlayer = exists && wgo.is_player;
            bool matches = exists && string.Equals(wgo.obj_id, objId, StringComparison.Ordinal);
            bool alreadyClaimed = matches && incomingDeathClaims.HasClaimed(uniqueId, objId, claimant);
            bool stillDown = exists && (wgo.is_dead || wgo.hp <= 0f);
            DeathClaimAdmission verdict = DeathClaimAdmissionPolicy.Decide(
                claimantAdmitted,
                claimant == LocalSteamId(),
                exists,
                isPlayer,
                exists && wgo.is_removed,
                matches,
                alreadyClaimed,
                stillDown);
            if (verdict == DeathClaimAdmission.Admit &&
                !incomingDeathClaims.Record(uniqueId, objId, claimant, restart: alreadyClaimed && !stillDown))
                verdict = DeathClaimAdmission.RefuseBudget;
            if (verdict == DeathClaimAdmission.Admit)
                return true;

            if (DeathClaimAdmissionPolicy.IsOffence(verdict, isPlayer))
            {
                if (refusedDeathClaimWarnings < MaxRefusedDeathClaimWarnings)
                {
                    refusedDeathClaimWarnings++;
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Refused a death claim from {claimant}: {verdict} " +
                        $"(uid={uniqueId}, obj_id='{objId}')");
                }
            }
            else
            {
                CoopMod.Logger.LogDebug(
                    $"{LogPrefix} Ignored a death claim from {claimant}: {verdict} " +
                    $"(uid={uniqueId}, obj_id='{objId}')");
            }
            return false;
        }

        private bool HasLiveLocalDeathClaim(long uniqueId, string objId)
        {
            // A component can stay enabled while the loaded game, save, or
            // world lifetime changes. Reconcile before this read, because a
            // stale local winner would reject a claim in the new world.
            RefreshRemoteDeathWorld();
            return localDeathClaims.Count > 0 &&
                localDeathClaims.HasLiveClaim(uniqueId, objId);
        }

        // The sender's claim beat this game's own, so the death is the
        // sender's. This game's dying animation is already playing; recording
        // the death suppresses the rest of its zero-health activity, as on
        // any receiver.
        private void LoseLocalDeathClaim(WorldGameObject wgo)
        {
            RefreshRemoteDeathWorld();
            localDeathClaims.MarkLost(wgo.unique_id, wgo.obj_id);
            NoteRemoteDeath(wgo);
            TryClearZeroHpLatch(wgo);
        }

        // The claim travels as the death animation and names the object state
        // it killed; the receiver takes the sender as the claimant.
        internal void SendWgoDeathAnimationEvent(long wgoUniqueId, string wgoObjId, CombatDeathBinding binding)
        {
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;
            if (!CombatDeathFrameCodec.CanWrite(binding)) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;

            using (var stream = new MemoryStream(160))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubWgoDeathAnimation);
                bw.Write(sequence);
                CombatDeathFrameCodec.Write(bw, wgoUniqueId, wgoObjId, binding);
                bw.Flush();
                SteamP2PManager.Instance?.BroadcastCombatSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }
        }
    }
}
