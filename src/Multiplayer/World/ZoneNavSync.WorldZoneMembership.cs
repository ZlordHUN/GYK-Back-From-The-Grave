using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class ZoneNavSync
    {
        // Private native fields, read the way WorldZoneSnapshotState reads them.
        // This install writes member lists, totem lists and zone references only.
        // It never runs the native grid-shape pass, so the per-object collider
        // initializer (which adds a collider component) cannot run from here.
        // Grids stay native and local.
        private static readonly FieldInfo ZoneMemberListField = typeof(WorldZone).GetField(
            "_wgos", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo ZoneTotemListField = typeof(WorldZone).GetField(
            "_totems", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo WgoZoneField = typeof(WorldGameObject).GetField(
            "_zone", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        // Zones whose list the host omitted, logged once per zone for this process.
        private static readonly HashSet<string> keptMembershipLogged = new HashSet<string>(StringComparer.Ordinal);

        private sealed class WgoIdentity : IEqualityComparer<WorldGameObject>
        {
            internal static readonly WgoIdentity Instance = new WgoIdentity();
            public bool Equals(WorldGameObject left, WorldGameObject right) => ReferenceEquals(left, right);
            public int GetHashCode(WorldGameObject value) => RuntimeHelpers.GetHashCode(value);
        }

        // Applies the host's membership after the snapshot has passed its sender,
        // session, sequence and layout checks. Every input is validated before the
        // first write. A zone whose list the host omitted keeps its current members.
        // Native RecalculateTotems then runs once per enabled, installed zone; it
        // runs no gameplay callback. Unknown member ids are skipped and logged once.
        private bool TryInstallWorldZoneMembership(WorldZoneSnapshotProjection projection, IList<ZoneNavWorldZoneSnapshot> offers)
        {
            if (projection == null || offers == null || ZoneMemberListField == null ||
                ZoneTotemListField == null || WgoZoneField == null || WorldMap.objs == null) return false;
            IList<WorldZone> zones = projection.Zones;
            if (zones.Count != offers.Count) return false;

            var byId = new Dictionary<long, WorldGameObject>();
            foreach (WorldGameObject wgo in WorldMap.objs)
            {
                if (wgo == null || wgo.is_removed || wgo.unique_id <= 0) continue;
                if (byId.ContainsKey(wgo.unique_id)) return false;
                byId.Add(wgo.unique_id, wgo);
            }
            var ids = new List<IList<long>>(offers.Count);
            foreach (ZoneNavWorldZoneSnapshot offer in offers) ids.Add(offer.Members);
            if (!WorldZoneMembershipPlan<WorldGameObject>.TryBuild(ids,
                id => byId.TryGetValue(id, out WorldGameObject found) ? found : null, out var plan)) return false;

            var owner = new Dictionary<WorldGameObject, WorldZone>(WgoIdentity.Instance);
            for (int z = 0; z < zones.Count; z++)
            {
                if (plan.Members[z] == null) continue; // omitted: keeps its own members
                foreach (WorldGameObject wgo in plan.Members[z])
                {
                    if (zones[z] == null || owner.ContainsKey(wgo)) return false;
                    owner.Add(wgo, zones[z]);
                }
            }
            // Objects that were members of an installed zone before this install lose
            // their zone reference unless the host's list places them in a zone.
            var previous = new HashSet<WorldGameObject>(WgoIdentity.Instance);
            for (int z = 0; z < zones.Count; z++)
            {
                WorldZone zone = zones[z];
                if (zone == null || !(ZoneMemberListField.GetValue(zone) is List<WorldGameObject> old)) return false;
                if (plan.Members[z] == null) continue; // omitted zone: its members are not cleared here
                foreach (WorldGameObject wgo in old) if (wgo != null) previous.Add(wgo);
            }

            // Validation is complete. Writes below run no native callback.
            for (int z = 0; z < zones.Count; z++)
            {
                if (plan.Members[z] == null)
                {
                    DropMembersOwnedElsewhere(zones[z], owner);
                    if (keptMembershipLogged.Add(zones[z].id))
                        CoopMod.Logger.LogInfo($"{LogPrefix} WorldZone {zones[z].id} member list omitted by the host; kept this machine's membership.");
                    continue;
                }
                var members = new List<WorldGameObject>(plan.Members[z]);
                var totems = new List<WorldGameObject>();
                foreach (WorldGameObject wgo in members)
                    if (wgo.obj_def != null && wgo.obj_def.IsTotem()) totems.Add(wgo);
                ZoneMemberListField.SetValue(zones[z], members);
                ZoneTotemListField.SetValue(zones[z], totems);
            }
            foreach (KeyValuePair<WorldGameObject, WorldZone> pair in owner) WgoZoneField.SetValue(pair.Key, pair.Value);
            foreach (WorldGameObject wgo in previous)
                if (!owner.ContainsKey(wgo)) WgoZoneField.SetValue(wgo, null);
            for (int z = 0; z < zones.Count; z++)
                if (plan.Members[z] != null && !zones[z].IsDisabled()) zones[z].RecalculateTotems();
            if (plan.Skipped > 0)
                CoopMod.Logger.LogInfo($"{LogPrefix} WorldZone membership skipped {plan.Skipped} member id(s) this machine does not hold (logged once per install).");
            return true;
        }

        // An object the host places in an installed zone leaves a kept zone, so
        // each object still belongs to at most one zone.
        private static void DropMembersOwnedElsewhere(WorldZone zone, Dictionary<WorldGameObject, WorldZone> owner)
        {
            if (!(ZoneMemberListField.GetValue(zone) is List<WorldGameObject> members)) return;
            members.RemoveAll(wgo => wgo != null && owner.ContainsKey(wgo));
            if (ZoneTotemListField.GetValue(zone) is List<WorldGameObject> totems)
                totems.RemoveAll(wgo => wgo != null && owner.ContainsKey(wgo));
        }
    }
}
