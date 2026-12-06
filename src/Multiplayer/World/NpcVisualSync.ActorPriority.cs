namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class NpcVisualSync
    {
        private static bool CanApplyRemoteFinalPose(TargetState state, uint sequence) =>
            state != null && state.LastSequence == sequence && state.Wgo != null &&
            !IsLocallyPresentedActor(state.Wgo);

        private static bool IsLocallyPresentedActor(WorldGameObject actor)
        {
            return actor != null && IsLocalCutsceneNpcActor(actor) &&
                (Patches.CutsceneSyncPatches.HasActiveLocalCutscenePresentation() ||
                 Patches.NpcInteractionSyncPatches.HasLocalNpcDialoguePresentation());
        }

        private void RetireRemotePoseForLocalActor(WorldGameObject actor)
        {
            if (actor == null || !targetStates.TryGetValue(actor.unique_id, out TargetState state) ||
                state == null || !object.ReferenceEquals(state.Wgo, actor)) return;
            if (state.PuppetEpoch == 0U && state.PositionSamples.Count == 0 &&
                state.LatestEntry == null && !state.HasReceivedPosition) return;

            // Keep sequence provenance to reject delayed old packets. Drop only
            // this actor's interpolation/puppet state, without restoring its old
            // network position over the new native graph's starting position.
            state.PositionSamples.Clear();
            state.LatestEntry = null;
            state.HasReceivedPosition = false;
            state.PuppetEpoch = 0U;
            RestoreLocalDepthSorting(state);
        }

        private void RetireLocalTailForRemoteActor(WorldGameObject actor)
        {
            if (actor == null || IsLocallyPresentedActor(actor)) return;
            int instanceId = actor.GetInstanceID();
            if (!localCutsceneActors.TryGetValue(instanceId, out WorldGameObject old) ||
                !object.ReferenceEquals(old, actor)) return;

            // A newer remote scene may claim Gerry spawned by the old local
            // Donkey scene. Retire Gerry only; Donkey keeps walking/broadcasting.
            localCutsceneActors.Remove(instanceId);
            hostEpochActors.Remove(actor.unique_id);
            pendingFinalPoseActors.Remove(actor.unique_id);
            sourceStates.Remove(actor.unique_id);
        }
    }
}
