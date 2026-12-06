using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        // ReallyUpdateComponent advances ovens, workers and gratitude crafts. It
        // is called by UpdateAllCrafts even for stations outside active chunks.
        // Their replicated progress is presentation, not another producer.
        internal static bool MayRunAutonomousCraft(CraftComponent craft)
        {
            var coop = OnlineCoopManager.Instance;
            if (coop == null || !coop.IsOnlineCoopEnabled || craft?.wgo == null ||
                IsDynamicMobCraft(craft))
                return true;
            if (!coop.IsHost)
                return false;

            // A client's paid selection has to reach the host before its lease
            // release. Never simulate the old recipe while that handoff is open.
            var sync = Instance;
            return sync == null ||
                (!sync.isApplyingRemoteCraftState && !GlobalRemoteApplyActive &&
                 !sync.remoteCraftAuthority.ContainsKey(craft.wgo.unique_id));
        }

        // Native CraftReally also immediately finishes zero-time gratitude jobs
        // whose recipe is not flagged is_auto. Their later ticks are autonomous.
        internal static bool HasAutonomousProduction(CraftComponent craft) =>
            craft?.current_craft?.is_auto == true || craft?.wgo?.is_current_craft_gratitude == true;

        internal static bool MayCompleteNativeCraft(CraftComponent craft) =>
            !HasAutonomousProduction(craft) || MayRunAutonomousCraft(craft);

        // P2EH-S3. A guest's Global Craft Control extraction reaches the host as craft state with the gratitude flag, but the
        // soul_extractor graph reads craft_started_from_gc, which only the starting game's own extraction window sets
        // (SoulExtractorGlobalControl). The host's finishing prefix calls this after MayCompleteNativeCraft, so a member and a
        // station whose client handoff is open never get here, and before the native finish: End clears the gratitude flag,
        // and an event on an inactive object runs after End, so the flag cannot be set from the end event itself. The write is
        // a plain parameter on the host's own object (no wire); the host session is read right before it.
        internal static void MarkSoulExtractorGlobalControl(CraftComponent craft)
        {
            try
            {
                WorldGameObject station = craft?.wgo;
                var coop = OnlineCoopManager.Instance;
                if (station == null || coop == null || craft.current_craft == null) return;
                if (!SoulExtractorGlobalControl.ShouldMark(coop.IsOnlineCoopEnabled && coop.IsHost,
                        ObserverReplayMarks.ReplayCausedNow(), craft.current_craft.end_event, station.obj_def?.attached_script,
                        station.is_current_craft_gratitude, station.GetParam(SoulExtractorGlobalControl.Parameter, 0f) > 0f))
                    return;
                station.SetParam(SoulExtractorGlobalControl.Parameter, 1f);
                CoopMod.Logger.LogInfo("[CraftSync] Marked a Global Craft Control extraction on soul extractor " +
                    station.unique_id + " before its end event.");
            }
            catch (Exception ex)
            {
                // Without the mark the host's graph takes the native hand-started branch: the soul is dropped, never lost.
                CoopMod.Logger.LogWarning("[CraftSync] Global Craft Control soul mark failed: " + ex.GetType().Name);
            }
        }
    }
}
