using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Observes the native catch's direct recipe writes. Does not replay a catch,
    /// grant fish, or infer a new unlock from an old discovery on disk.
    /// </summary>
    internal static class FishingRecipeUnlockSync
    {
        private static CatchScope active;
        private static object generation = new object();

        internal sealed class CatchScope
        {
            internal TechSync Sync;
            internal TechSync.FishingRecipeTarget Target;
            internal FishingGUI Gui;
            internal Item Fish;
            internal string FishItemId, FishId, CraftId, Discovery, ReservoirId;
            internal ReservoirsDefinition Reservoir;
            internal GameBalance Balance;
            internal List<string> Known, Crafts;
            internal int Distance, CraftCount;
            internal bool Used;

            internal bool StillBound(FishingGUI gui, bool success, Item fish, int distance) =>
                ReferenceEquals(active, this) && !Used && success &&
                ReferenceEquals(Gui, gui) && ReferenceEquals(Fish, fish) && fish != null &&
                fish.id == FishItemId && distance == Distance &&
                ReferenceEquals(gui.reservoir_data, Reservoir) && Reservoir.id == ReservoirId &&
                ReferenceEquals(GameBalance.me, Balance) && Target.IsStillBound() &&
                ReferenceEquals(Target.Save.known_fishes, Known) &&
                ReferenceEquals(Target.Save.unlocked_crafts, Crafts);
        }

        internal static void Begin(FishingGUI gui, bool success, Item fish, int distance,
            out CatchScope scope)
        {
            scope = null;
            // A nested catch supersedes the outer observation. Never let its
            // completion attribute a different fish's mutations to the old GUI.
            active = null;
            object observation = generation = new object();
            if (gui == null || !gui.taking_out_animation_finished || !success || fish == null) return;
            var sync = TechSync.Instance;
            try
            {
                if (sync == null || !sync.TryCaptureFishingRecipeTarget(out var target) ||
                    !ReferenceEquals(generation, observation)) return;
                var candidate = new CatchScope
                {
                    Sync = sync, Target = target, Gui = gui, Fish = fish, FishItemId = fish.id,
                    Distance = distance, Reservoir = gui.reservoir_data,
                    ReservoirId = gui.reservoir_data?.id, Balance = GameBalance.me,
                    Known = target.Save.known_fishes, Crafts = target.Save.unlocked_crafts
                };
                scope = active = candidate;
                if (candidate.Reservoir == null || candidate.Balance == null ||
                    candidate.Known == null || candidate.Crafts == null || distance < 1 || distance > 3) return;
                candidate.FishId = fish.definition?.GetNameWithoutQualitySuffix();
                if (!candidate.StillBound(gui, success, fish, distance) || string.IsNullOrEmpty(candidate.FishId)) return;
                candidate.Discovery = candidate.ReservoirId + ":" + distance + ":" + candidate.FishId;
                if (candidate.Known.Contains(candidate.Discovery) ||
                    !TryResolve(candidate.FishId, out candidate.CraftId) ||
                    !target.IsCurrent() || !candidate.StillBound(gui, success, fish, distance))
                {
                    candidate.CraftId = null;
                    return;
                }
                candidate.CraftCount = candidate.Crafts.Count;
            }
            catch (Exception)
            {
                if (scope != null) scope.CraftId = null;
            }
        }

        internal static void Complete(CatchScope scope, FishingGUI gui, bool success, Item fish,
            int distance, bool ranOriginal)
        {
            if (scope == null) return;
            try
            {
                if (!ranOriginal || string.IsNullOrEmpty(scope.CraftId) ||
                    !scope.StillBound(gui, success, fish, distance) ||
                    !scope.Known.Contains(scope.Discovery)) return;
                int count = scope.Crafts.Count;
                // These are the native method's final two direct Adds. A mere
                // pre-existing membership, aborted catch, or unrelated unlock
                // is not evidence that this catch committed its recipe pair.
                if (count < scope.CraftCount + 2 || scope.Crafts[count - 2] != scope.CraftId ||
                    scope.Crafts[count - 1] != "t_" + scope.CraftId) return;
                scope.Used = true;
                scope.Sync.QueueFishingRecipeUnlock(scope.Target, scope.FishId, scope.CraftId);
            }
            catch (Exception) { /* Optional sync must not break native fish collection. */ }
        }

        internal static void End(CatchScope scope)
        {
            if (ReferenceEquals(active, scope)) active = null;
        }

        /// <summary>
        /// Splits a native discovery key, reservoir:distance:species, as the catch
        /// observer writes it. Only a distance from 1 to 3 is accepted.
        /// </summary>
        internal static bool TryParseDiscovery(string discovery, out string fishId)
        {
            fishId = null;
            if (string.IsNullOrEmpty(discovery)) return false;
            int first = discovery.IndexOf(':');
            if (first <= 0) return false;
            int second = discovery.IndexOf(':', first + 1);
            if (second <= first + 1 || second == discovery.Length - 1) return false;
            string distance = discovery.Substring(first + 1, second - first - 1);
            if (distance != "1" && distance != "2" && distance != "3") return false;
            fishId = discovery.Substring(second + 1);
            return true;
        }

        /// <summary>True when the balance data lists a catchable fish with this quality-free name.</summary>
        internal static bool IsCatchableFish(string fishId)
        {
            var balance = GameBalance.me;
            if (balance?.fishes_data == null || string.IsNullOrEmpty(fishId)) return false;
            foreach (var fish in balance.fishes_data)
                if (fish != null && !string.IsNullOrEmpty(fish.item_id) &&
                    ItemDefinition.StaticGetNameWithoutQualitySuffix(fish.item_id) == fishId) return true;
            return false;
        }

        internal static bool TryResolve(string fishId, out string craftId)
        {
            craftId = null;
            var balance = GameBalance.me;
            if (balance == null || string.IsNullOrEmpty(fishId)) return false;
            // Match FishingGUI.UpdateTakingOut, including exact frog equality
            // and the first native-order fallback with a fillet_fish output.
            string id = fishId == "fish_frog_green" ? "raw_meat_sliced_from_fish_frog_green" : fishId + "_fillet";
            CraftDefinition craft = balance.GetDataOrNull<CraftDefinition>(id);
            if (craft == null && balance.craft_data != null)
            {
                foreach (var candidate in balance.craft_data)
                {
                    bool needsFish = false;
                    if (candidate?.needs == null || candidate.output == null) continue;
                    foreach (var need in candidate.needs)
                        if (need != null && need.id == fishId) { needsFish = true; break; }
                    if (!needsFish) continue;
                    foreach (var output in candidate.output)
                        if (output?.id != null && output.id.Contains("fillet_fish")) { craft = candidate; break; }
                    if (craft != null) break;
                }
            }
            if (!ReferenceEquals(GameBalance.me, balance) || string.IsNullOrEmpty(craft?.id)) return false;
            craftId = craft.id;
            return true;
        }
    }
}
