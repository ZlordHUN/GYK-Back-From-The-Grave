using System.Collections.Generic;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The host's counted view of what members do to shared world objects
    // through SpawnSync (Phase A, S13e). A member's placement or replacement of a
    // world object is applied and noted, never refused (decision D11, 2026-10-28),
    // so each path below records an occurrence and writes its first sixteen log
    // lines and then one per power of two. Oversize identifiers and stale or
    // unverifiable placement retries are dropped before world mutation. A member's
    // building placement is decided by the host before the builder pays (decision 75).
    // The other edits are still applied and observed; the decisions about which of
    // those to refuse stay open findings; see STATE_BOUNDARY_CATALOG.md.
    public partial class SpawnSync
    {
        private readonly SpawnSyncPlacementBook placementBook = new SpawnSyncPlacementBook();
        private readonly LaneObserver memberPlacements = new LaneObserver();
        private readonly LaneObserver unauthorizedFlowPlacements = new LaneObserver();
        private readonly LaneObserver interactionEventRewrites = new LaneObserver();
        private readonly LaneObserver npcOverwrites = new LaneObserver();
        private readonly LaneObserver refusedIdentifiers = new LaneObserver();
        private readonly LaneObserver evictedPlacements = new LaneObserver();
        // The oldest scene spawn record dropped to make room in its bounded book (guide P1-02).
        private readonly LaneObserver evictedSceneSpawns = new LaneObserver();
        // The builder's own placement answers, refused. They come back with every retry of a refused placement (guide P1-02).
        private readonly Dictionary<string, LaneObserver> placementAnswerRefusals = new Dictionary<string, LaneObserver>();

        internal int MemberPlacementCount => memberPlacements.Count;
        internal int UnauthorizedFlowPlacementCount => unauthorizedFlowPlacements.Count;
        internal int InteractionEventRewriteCount => interactionEventRewrites.Count;
        internal int NpcOverwriteCount => npcOverwrites.Count;
        internal int RefusedIdentifierCount => refusedIdentifiers.Count;
        internal int EvictedPlacementCount => evictedPlacements.Count;
        internal int EvictedSceneSpawnCount => evictedSceneSpawns.Count;

        private void ResetMemberEditObservers()
        {
            memberPlacements.Reset();
            unauthorizedFlowPlacements.Reset();
            interactionEventRewrites.Reset();
            npcOverwrites.Reset();
            refusedIdentifiers.Reset();
            evictedPlacements.Reset();
            evictedSceneSpawns.Reset();
            placementAnswerRefusals.Clear();
        }

        // True when a name in the frame is longer than any the game writes. The
        // frame is then dropped before it changes anything, and the drop is
        // counted and logged with the shared bound.
        private bool HasOversizeIdentifier(
            CSteamID sender, string frame, string first, string second = null, string third = null)
        {
            if (!SpawnSyncBounds.IsOversize(first) && !SpawnSyncBounds.IsOversize(second) &&
                !SpawnSyncBounds.IsOversize(third))
                return false;
            if (refusedIdentifiers.Record())
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Refused {frame} from {sender}: a name is longer than " +
                    $"{SpawnSyncBounds.MaxIdentifierLength} characters (refused names so far: {refusedIdentifiers.Count})");
            return true;
        }

        // The host rebuilt a member's building from the object the member
        // serialized. The host first checked the intent (admission, recipe, zone and
        // footprint) and reserved the footprint; the builder then paid, and this
        // placement is the reserved one (decision 75). A retry of a placed object is
        // answered from the placement book and is observed here again.
        private void ObserveMemberPlacement(CSteamID sender, string objId, bool retry)
        {
            if (!memberPlacements.Record()) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Built a member's reserved building placement: sender {sender}, " +
                $"obj_id '{LaneObserver.Name(objId)}', retry {retry} (so far: {memberPlacements.Count})");
        }

        // A member without NPC visual authority moved or switched a story
        // object. Only a completed route needs that authority; this is the rest.
        private void ObserveUnauthorizedFlowPlacement(CSteamID sender, WorldGameObject target, string gdPointTag, bool active)
        {
            if (!unauthorizedFlowPlacements.Record()) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Observed a member without NPC authority place a story object: sender {sender}, " +
                $"obj_id '{LaneObserver.Name(target?.obj_id)}', gd_point '{LaneObserver.Name(gdPointTag)}', " +
                $"active {active}; applied, not enforced (so far: {unauthorizedFlowPlacements.Count})");
        }

        // A member rewrote the queued interaction events of a world object. The
        // frame's origin must be the sender; nothing else about it is checked.
        private void ObserveInteractionEventsRewrite(CSteamID sender, WorldGameObject target, List<string> events)
        {
            if (SameInteractionEvents(target?.custom_interaction_events, events)) return;
            if (!interactionEventRewrites.Record()) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Observed a member rewrite the interaction events of a world object: sender {sender}, " +
                $"obj_id '{LaneObserver.Name(target?.obj_id)}', events {events?.Count ?? 0}; " +
                $"applied, not enforced (so far: {interactionEventRewrites.Count})");
        }

        // A member with NPC visual authority replaced the state of an NPC the
        // host already holds with the state it serialized.
        private void ObserveNpcOverwrite(CSteamID sender, WorldGameObject existing, string objId)
        {
            if (!npcOverwrites.Record()) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Observed a member with NPC authority overwrite an NPC the host holds: sender {sender}, " +
                $"obj_id '{LaneObserver.Name(objId ?? existing?.obj_id)}'; applied, not enforced " +
                $"(so far: {npcOverwrites.Count})");
        }

        private void NoteEvictedPlacement(CSteamID sender)
        {
            if (!evictedPlacements.Record()) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Dropped the oldest retry mapping for {sender}'s placements; " +
                $"the monotonic replay floor still rejects it, keeping at most {SpawnSyncPlacementBook.MaxPerSender} " +
                $"recent mappings (so far: {evictedPlacements.Count})");
        }

        // The builder's own placement answer, refused. The answer comes back with every retry, two seconds apart, for
        // as long as its reason lasts, so each reason has a count of its own: the rule's refusal kinds, and the admission's
        // reasons for settling nothing. A reason writes its first sixteen lines in full, then one at each power of two.
        private LaneObserver PlacementAnswerRefusals(string kind)
        {
            if (!placementAnswerRefusals.TryGetValue(kind, out LaneObserver observer))
                placementAnswerRefusals[kind] = observer = new LaneObserver();
            return observer;
        }

        // An observer, as the ones above: it counts and writes, and assigns nothing, not even a local. The reason's counter
        // is asked for twice, which is one dictionary lookup more and keeps it so.
        private void WritePlacementAnswerRefusal(string kind, string line)
        {
            if (!PlacementAnswerRefusals(kind).Record()) return;
            CoopMod.Logger.LogWarning($"{LogPrefix} {line} (so far: {PlacementAnswerRefusals(kind).Count})");
        }

        private static bool SameInteractionEvents(List<string> current, List<string> incoming)
        {
            int currentCount = current?.Count ?? 0;
            int incomingCount = incoming?.Count ?? 0;
            if (currentCount != incomingCount) return false;
            for (int i = 0; i < currentCount; i++)
            {
                if (!string.Equals(current[i], incoming[i], System.StringComparison.Ordinal)) return false;
            }
            return true;
        }
    }
}
