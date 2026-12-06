using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Late-joining tavern visitors (guide F3). The native engine resolves its visitor ids to world objects once, when
    /// the snapshot is applied, and the periodic world snapshot never carries an NPC. So a member that joins while visitors
    /// stand in the tavern gets them in two parts: the host sends each live visitor object once to that peer (the host
    /// side below), and the member's visitor list picks up each object when it arrives (the member side below).
    /// Neither side moves a visitor, runs an event or replays a script.
    /// </summary>
    internal static class TavernVisitorArrivals
    {
        /// <summary>The custom tag of the event visitors the four tavern event graphs spawn.</summary>
        internal const string EventVisitorTag = "npc_event_visitor";
        /// <summary>The zone whose objects hold the event visitors.</summary>
        internal const string TavernZoneId = "players_tavern";
        /// <summary>At most this many objects go out per list; the snapshot refuses a larger visitor list as well.</summary>
        internal const int MaximumPerList = TavernEngineSnapshot.MaximumEntries;

        private static readonly FieldInfo VisitorIds = Field(typeof(PlayersTavernEngine), "visitors_unique_ids", typeof(List<long>));

        /// <summary>What the member did with one arrived object.</summary>
        internal enum Outcome
        {
            /// <summary>The object was added to the engine's visitor list.</summary>
            Appended = 0,
            /// <summary>A dead cache entry of the same id was replaced by the arrived object.</summary>
            Replaced = 1,
            /// <summary>The engine does not name this id (an event visitor, or a snapshot not applied yet). Nothing changed.</summary>
            NotNamed = 2,
            /// <summary>The visitor list already holds this object. Nothing changed.</summary>
            AlreadyListed = 3,
            /// <summary>The frame, the session, the engine or the object failed a check. Nothing changed.</summary>
            Refused = 4
        }

        // ------------------------------------------------------------------ host side

        /// <summary>
        /// The live objects a joiner is sent, once each: the engine's visitors (each id resolved through the world, as the
        /// native resolve does) and then the event visitors in the tavern zone. An entry is live when its id resolves to
        /// that very object and the object is not removed. Each list is cut at <see cref="MaximumPerList"/>; the number of
        /// objects left out is returned in <paramref name="omitted"/>. Reads only: no incarnation is made and nothing moves.
        /// </summary>
        internal static List<WorldGameObject> SelectLiveVisitors(PlayersTavernEngine engine,
            IList<WorldGameObject> zoneObjects, out int omitted)
        {
            omitted = 0;
            var selected = new List<WorldGameObject>();
            var seen = new HashSet<long>();
            if (engine != null && VisitorIds != null && DlcWorkerRecordStateBoundary.TryValidateTavern(engine, out _) &&
                VisitorIds.GetValue(engine) is List<long> ids)
            {
                int taken = 0;
                foreach (long id in ids.ToArray())
                {
                    if (id <= 0L || seen.Contains(id)) continue;
                    WorldGameObject visitor = WorldMap.GetWorldGameObjectByUniqueId(id, false);
                    if (!IsLive(visitor, id)) continue;
                    if (taken >= MaximumPerList) { omitted++; continue; }
                    taken++;
                    seen.Add(id);
                    selected.Add(visitor);
                }
            }

            if (zoneObjects != null)
            {
                int taken = 0;
                foreach (WorldGameObject candidate in new List<WorldGameObject>(zoneObjects))
                {
                    if (candidate == null || candidate.is_removed || candidate.custom_tag != EventVisitorTag) continue;
                    long id = candidate.unique_id;
                    if (id <= 0L || seen.Contains(id)) continue;
                    if (!IsLive(candidate, id) || !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(id, false), candidate)) continue;
                    if (taken >= MaximumPerList) { omitted++; continue; }
                    taken++;
                    seen.Add(id);
                    selected.Add(candidate);
                }
            }

            return selected;
        }

        /// <summary>True when the object is a registered, not removed, non-player world object with the named id.</summary>
        internal static bool IsLive(WorldGameObject visitor, long uniqueId)
        {
            return visitor != null && uniqueId > 0L && visitor.unique_id == uniqueId && !visitor.is_removed &&
                !visitor.is_player && !string.IsNullOrEmpty(visitor.obj_id) && visitor.obj_id != "0";
        }

        // ------------------------------------------------------------------ member side

        /// <summary>
        /// Adds an arrived object to the member's engine visitor list when the engine names its id and the list lacks it. The
        /// engine's own resolve is never called, and no tavern snapshot apply may be in flight. <paramref name="admitted"/>
        /// answers null while the frame's sender is the lobby host of the current session and the sync lease is current;
        /// <paramref name="currentEngine"/> answers the engine of the save that is live now. Both are checked again
        /// immediately before the write, since a check can run game callbacks. Anything else changes nothing.
        /// </summary>
        internal static Outcome TryAdd(PlayersTavernEngine engine, Func<PlayersTavernEngine> currentEngine,
            WorldGameObject visitor, Func<string> admitted)
        {
            if (engine == null || visitor == null || currentEngine == null || admitted == null || VisitorIds == null)
                return Outcome.Refused;
            long uniqueId = visitor.unique_id;
            if (uniqueId <= 0L || visitor.is_removed || visitor.is_player) return Outcome.Refused;

            // Every host spawn reaches this check, so the plain id lookup comes first and costs nothing for an unnamed id.
            var ids = VisitorIds.GetValue(engine) as List<long>;
            if (ids == null || ids.Count > MaximumPerList) return Outcome.Refused;
            if (!ids.Contains(uniqueId)) return Outcome.NotNamed;

            if (TavernSnapshotApplication.ApplyInFlight || admitted() != null ||
                !ReferenceEquals(engine, currentEngine())) return Outcome.Refused;
            if (!DlcWorkerRecordStateBoundary.TryValidateTavern(engine, out _)) return Outcome.Refused;

            List<WorldGameObject> cache = engine.visitors;
            if (!ReferenceEquals(VisitorIds.GetValue(engine), ids) || cache == null || cache.Count > MaximumPerList)
                return Outcome.Refused;

            int dead = -1;
            for (int i = 0; i < cache.Count; i++)
            {
                WorldGameObject listed = cache[i];
                if (ReferenceEquals(listed, visitor)) return Outcome.AlreadyListed;
                if (ReferenceEquals(listed, null) || listed.unique_id != uniqueId) continue;
                // The same id under a live other object is not ours to replace; a destroyed one is a dead entry.
                if (listed != null) return Outcome.AlreadyListed;
                dead = i;
            }

            if (dead < 0 && cache.Count >= MaximumPerList) return Outcome.Refused;
            if (!ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false), visitor)) return Outcome.Refused;

            // The checks above can run game callbacks: the write follows only if every root is still the one admitted.
            if (TavernSnapshotApplication.ApplyInFlight || admitted() != null || !ReferenceEquals(engine, currentEngine()) ||
                !ReferenceEquals(engine.visitors, cache) || !ReferenceEquals(VisitorIds.GetValue(engine), ids) ||
                !ids.Contains(uniqueId) || visitor.is_removed ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false), visitor)) return Outcome.Refused;

            if (dead >= 0)
            {
                if (dead >= cache.Count || cache[dead] != null) return Outcome.Refused;
                cache[dead] = visitor;
                return Outcome.Replaced;
            }
            if (cache.Count >= MaximumPerList) return Outcome.Refused;
            cache.Add(visitor);
            return Outcome.Appended;
        }

        private static FieldInfo Field(Type type, string name, Type expected)
        {
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field != null && field.FieldType == expected && !field.IsInitOnly ? field : null;
        }
    }
}
