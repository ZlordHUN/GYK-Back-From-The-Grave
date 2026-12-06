using System;
using System.Collections.Generic;
using System.Reflection;
using DLCRefugees;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class DLCSync
    {
        private RefugeeReceiveScope acceptedRefugeeMusicScope;
        private RefugeeCampMusic acceptedRefugeeMusic;
        private RefugeeCampMusicAlarich acceptedRefugeeAlarichMusic;
        private RefugeeMusicEntry refugeeMusicEntry;
        private static readonly FieldInfo RefugeeMusicZones = typeof(WorldZone).GetField(
            "_all_zones", BindingFlags.Static | BindingFlags.NonPublic);
        private const int MaximumMusicZones = 1024, MaximumMusicParents = 64;

        // Native UpdateZone exits the old zone before assigning/entering the new
        // one. Never change an occupied zone's override while receiving state:
        // native exit must still stop the exact track started on its entry.
        internal RefugeeMusicEntry BeginRefugeeMusicEntry(PlayerComponent player)
        {
            if (refugeeMusicEntry != null)
            {
                // A nested transition invalidates the outer continuation; do
                // not restore its entry authority when nested native work ends.
                refugeeMusicEntry.Valid = false;
                return null;
            }
            var scope = acceptedRefugeeMusicScope;
            var game = MainGame.me;
            var online = OnlineCoopManager.Instance;
            if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage() || scope == null || !scope.IsStillBound() || player == null || !player.is_local_player ||
                game?.player == null || online == null || !ReferenceEquals(online.LocalPlayerComponent, player)) return null;
            var entry = new RefugeeMusicEntry
            {
                Owner = this, Game = game, PlayerWgo = game.player, Player = player,
                Online = online, Previous = player.current_zone, Bound = scope.IsStillBound, Valid = true
            };
            refugeeMusicEntry = entry;
            if (!ReferenceEquals(player.wgo, entry.PlayerWgo) || !entry.Valid ||
                !ReferenceEquals(refugeeMusicEntry, entry) || !scope.IsStillBound())
            { EndRefugeeMusicEntry(entry); return null; }
            return entry;
        }

        internal void EndRefugeeMusicEntry(RefugeeMusicEntry entry)
        {
            if (entry == null) return;
            entry.Valid = false;
            if (ReferenceEquals(refugeeMusicEntry, entry)) refugeeMusicEntry = null;
        }

        internal sealed class RefugeeMusicEntry
        {
            internal DLCSync Owner;
            internal MainGame Game;
            internal WorldGameObject PlayerWgo;
            internal PlayerComponent Player;
            internal OnlineCoopManager Online;
            internal WorldZone Previous;
            internal Func<bool> Bound;
            internal bool Valid, Attempted;

            internal bool Current(WorldZone zone) => Valid && Bound != null && Bound() && Owner != null &&
                RefugeeCampSnapshot.EnsureRecordTypeCoverage() &&
                ReferenceEquals(Owner.refugeeMusicEntry, this) && Game != null && MainGame.game_started &&
                ReferenceEquals(MainGame.me, Game) && PlayerWgo != null && ReferenceEquals(Game.player, PlayerWgo) &&
                Online != null && ReferenceEquals(OnlineCoopManager.Instance, Online) && Player != null &&
                ReferenceEquals(Online.LocalPlayerComponent, Player) && Player.is_local_player &&
                ReferenceEquals(Player.wgo, PlayerWgo) &&
                zone != null && !ReferenceEquals(Previous, zone) && ReferenceEquals(Player.current_zone, zone);
        }

        internal void PrepareRefugeeMusicForEntry(WorldZone zone)
        {
            var entry = refugeeMusicEntry;
            if (entry == null) return;
            if (entry.Attempted) { entry.Valid = false; return; }
            entry.Attempted = true;
            try
            {
                var scope = acceptedRefugeeMusicScope;
                if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage() || scope == null || !entry.Current(zone) || !scope.IsStillBound()) return;
                var camp = acceptedRefugeeMusic;
                var alarich = acceptedRefugeeAlarichMusic;
                if (!RefugeeMusicSelection.TryGetTrack(zone.id, camp, alarich, out string track)) return;
                // Freeze the visible target before callback-capable ownership
                // checks. The receipt is only a successfully published snapshot.
                var target = MusicZoneTarget.Capture(zone, entry.Game);
                if (target == null) return;
                Func<bool> current = () => ReferenceEquals(acceptedRefugeeMusicScope, scope) &&
                    RefugeeCampSnapshot.EnsureRecordTypeCoverage() &&
                    acceptedRefugeeMusic == camp && acceptedRefugeeAlarichMusic == alarich &&
                    scope.Data.camp_music == camp && scope.Data.camp_music_alarich == alarich &&
                    entry.Current(zone) && scope.IsStillBound();
                if (!current() || !scope.IsAuthorized() || !current() || !target.Current() || !current() || !target.SameFields()) return;
                // One plain field assignment. Native entry owns playback and
                // native exit owns stopping it; no engine/zone/audio replay.
                zone.ovr_music = track;
            }
            catch (Exception) { /* Presentation failure must not block native zone entry. */ }
        }

        private sealed class MusicZoneTarget
        {
            private WorldZone target;
            private string id, before;
            private MainGame game;
            private Transform root;
            private List<WorldZone> registry;
            private WorldZone[] zones;
            private string[] ids;
            private Transform[] parents;

            internal static MusicZoneTarget Capture(WorldZone zone, MainGame game)
            {
                if (RefugeeMusicZones == null || RefugeeMusicZones.FieldType != typeof(List<WorldZone>) ||
                    zone == null || game == null || game.world_root == null) return null;
                var value = new MusicZoneTarget { target = zone, id = zone.id, before = zone.ovr_music,
                    game = game, root = game.world_root, registry = RefugeeMusicZones.GetValue(null) as List<WorldZone> };
                if (value.registry == null || value.registry.Count > MaximumMusicZones) return null;
                value.zones = value.registry.ToArray(); value.ids = new string[value.zones.Length];
                int matches = 0;
                for (int i = 0; i < value.zones.Length; i++)
                {
                    if (value.zones[i] == null) return null;
                    value.ids[i] = value.zones[i].id;
                    if (value.ids[i] == value.id)
                    {
                        if (!ReferenceEquals(value.zones[i], zone)) return null;
                        matches++;
                    }
                }
                if (matches != 1) return null;
                var chain = new List<Transform>();
                var cursor = zone.transform;
                for (int i = 0; cursor != null && i < MaximumMusicParents; i++)
                {
                    chain.Add(cursor);
                    if (ReferenceEquals(cursor, value.root)) break;
                    cursor = cursor.parent;
                }
                if (chain.Count == 0 || !ReferenceEquals(chain[chain.Count - 1], value.root)) return null;
                value.parents = chain.ToArray();
                return value.Current() ? value : null;
            }

            internal bool Current()
            {
                if (target == null || parents == null ||
                    !ReferenceEquals(target.transform, parents[0])) return false;
                for (int i = 0; i < parents.Length; i++)
                    if (parents[i] == null || (i + 1 < parents.Length && !ReferenceEquals(parents[i].parent, parents[i + 1]))) return false;
                return SameFields();
            }

            internal bool SameFields()
            {
                if (game == null || !ReferenceEquals(MainGame.me, game) || root == null ||
                    !ReferenceEquals(game.world_root, root) || target == null || target.id != id || target.ovr_music != before ||
                    !ReferenceEquals(RefugeeMusicZones.GetValue(null), registry) || registry.Count != zones.Length) return false;
                for (int i = 0; i < zones.Length; i++)
                    if (!ReferenceEquals(registry[i], zones[i]) || zones[i] == null || zones[i].id != ids[i]) return false;
                return true;
            }
        }
    }
}
