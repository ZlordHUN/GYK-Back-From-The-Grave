using System;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Refreshes the local ordinary sermon's cached quality at its native start.
    /// This is not a sermon lease, reward allocation, or host-authority protocol.
    /// </summary>
    internal static class SermonQualityRefresh
    {
        private static readonly FieldInfo Resources = Field(typeof(PrayCraftGUI), "_res_craft");
        private static readonly FieldInfo Quality = Field(typeof(PrayCraftGUI), "_cur_quality");
        private static readonly FieldInfo Selected = Field(typeof(PrayCraftGUI), "_selected_item");
        private static readonly FieldInfo Blocked = Field(typeof(PrayCraftGUI), "_block_close");
        private static readonly FieldInfo ResourceSelected = Field(typeof(ResourceBasedCraftGUI), "_selected_item");
        private static readonly FieldInfo ResourceRecipe = Field(typeof(ResourceBasedCraftGUI), "_current_craft_definition");
        private static Binding active, busy;
        private static object generation = new object(), gate;
        private static bool onlineMenu;
        private static float lastNotice = float.NegativeInfinity;

        internal sealed class OpenScope
        {
            internal Binding Candidate;
        }

        internal sealed class StartScope
        {
            internal Binding Candidate;
        }

        internal static bool BeginOpen(PrayCraftGUI gui, WorldGameObject altar, out OpenScope scope)
        {
            scope = null;
            if (RejectReentry()) return false;
            active = null;
            generation = new object();
            onlineMenu = OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
            if (!onlineMenu) return true;
            scope = new OpenScope();
            gate = scope;
            try
            {
                var binding = new Binding(gui, altar, generation);
                scope.Candidate = busy = binding;
                if (!binding.Capture()) { binding.Invalid = true; Notice(); return false; }
                return true;
            }
            catch (Exception)
            {
                if (scope.Candidate != null) scope.Candidate.Invalid = true;
                Notice();
                return false;
            }
        }

        internal static void CompleteOpen(OpenScope scope, bool originalRan)
        {
            if (scope == null || !ReferenceEquals(gate, scope)) return;
            var binding = scope.Candidate;
            try
            {
                // ResourceBasedCraftGUI.Open can return early if already open.
                // Never bind the requested altar unless that exact menu actually
                // shows it after the complete native Open call.
                if (!originalRan || binding == null || !binding.Current(true) ||
                    !binding.ZoneCurrent() || !binding.Current(true) ||
                    !Finite((float)Quality.GetValue(binding.Gui)))
                {
                    if (binding != null) binding.Invalid = true;
                    return;
                }
                active = binding;
            }
            catch (Exception) { if (binding != null) binding.Invalid = true; }
        }

        internal static void EndOpen(OpenScope scope, Exception error)
        {
            if (scope == null || !ReferenceEquals(gate, scope)) return;
            if (error != null && scope.Candidate != null)
            {
                Retire(scope.Candidate);
            }
            busy = null;
            gate = null;
        }

        internal static bool BeforeStart(PrayCraftGUI gui, out StartScope scope)
        {
            scope = null;
            if (RejectReentry()) return false;
            // A disconnect does not turn an old online GUI into an offline
            // permission. Only an explicit fresh offline Open clears its origin.
            if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true && !onlineMenu) return true;
            var binding = active;
            // A late click from a different GUI must not retire a newly opened
            // menu's binding. It still fails closed without touching that UI.
            if (binding != null && !ReferenceEquals(binding.Gui, gui)) binding = null;
            scope = new StartScope { Candidate = binding };
            gate = scope;
            busy = binding;
            try
            {
                // Match the native method's first no-op exactly. It must not
                // consume our once-per-open start or query church quality.
                if (gui != null && Blocked != null && (bool)Blocked.GetValue(gui)) return true;
                if (binding == null || binding.Started || !ReferenceEquals(binding.Gui, gui) ||
                    !binding.Current(true)) return Fail(binding);
                var selection = new Selection(binding);
                if (!selection.Current() || !binding.ZoneCurrent() || !binding.Current(true) ||
                    !selection.Current()) return Fail(binding);
                // These native getters may resolve a lazy definition. The
                // selected Item and both UI recipe references stay pinned across
                // them; a quality variant need not equal the base UI recipe.
                var definition = selection.Item.definition;
                if (!binding.Current(true) || !selection.Current() || definition == null) return Fail(binding);
                var linked = definition.linked_craft;
                if (!ReferenceEquals(linked, selection.Prayer) || !binding.Current(true) ||
                    !selection.Current()) return Fail(binding);

                // GetTotalQuality recomputes the current zone members' quality;
                // it also calls OnQualityComputed, so the entire continuation is
                // checked afterward. Do not mutate zone membership or totems.
                float quality = binding.Zone.GetTotalQuality();
                if (!Finite(quality) || !binding.Current(true) || !selection.Current() ||
                    !binding.ZoneCurrent() || !binding.Current(true) || !selection.Current()) return Fail(binding);

                // No callback between the last proof and this backing-field
                // write. Native later CalculatePray reads this frozen value.
                // Even a subsequent native exception cannot replay this start.
                binding.Started = true;
                Quality.SetValue(gui, quality);
                return true;
            }
            catch (Exception) { return Fail(binding); }
        }

        internal static void EndStart(StartScope scope, Exception error)
        {
            if (scope == null || !ReferenceEquals(gate, scope)) return;
            if (error != null) Retire(scope.Candidate);
            busy = null;
            gate = null;
        }

        internal static void MenuHiding(BaseGUI menu)
        {
            // The native sermon hides this menu too: retain its frozen quality,
            // but never let direct resource-menu reopen revive an old binding.
            // This observes BaseGUI.Hide entry, after the resource override's
            // CanClose gate and before base-hide callbacks can reopen the menu.
            var opened = active;
            var opening = busy;
            bool matchesOpened = opened != null && ReferenceEquals(opened.Menu, menu);
            bool matchesOpening = opening != null && ReferenceEquals(opening.Menu, menu);
            if (!matchesOpened && !matchesOpening) return;
            if (matchesOpened) Retire(opened);
            // During native Open, only the tentative candidate exists. A quality
            // callback cannot close/reopen its resource menu and then have the
            // old native Open certified from coincidentally matching references.
            if (matchesOpening) Retire(opening);
        }

        private static bool RejectReentry()
        {
            if (gate == null) return false;
            if (busy != null)
            {
                Retire(busy);
                generation = new object();
            }
            return true;
        }

        private static bool Fail(Binding binding)
        {
            Retire(binding);
            Notice();
            return false;
        }

        private static void Retire(Binding binding)
        {
            if (binding == null) return;
            binding.Invalid = true;
            if (ReferenceEquals(active, binding)) active = null;
            // onlineMenu remains as a small origin tombstone; do not retain an
            // old save/world graph after closure, failure or native exceptions.
        }

        private static void Notice()
        {
            // Never hide a GUI: a callback may already have replaced it. One
            // bounded local message also avoids repeated keypress log/chat spam.
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now >= lastNotice && now - lastNotice < 3f) return;
                lastNotice = now;
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] The sermon menu is no longer current. Close it and reopen the altar, then select your prayer again.");
            }
            catch (Exception) { }
        }

        internal sealed class Binding
        {
            internal readonly PrayCraftGUI Gui;
            internal readonly WorldGameObject Altar;
            internal readonly object Generation;
            internal ResourceBasedCraftGUI Menu;
            internal WorldZone Zone;
            internal bool Invalid, Started;
            private MainGame game;
            private GameSave save;
            private WorldGameObject player;
            private Item playerData;
            private GUIElements elements;
            private OnlineCoopManager coop;
            private SteamP2PManager transport;
            private ActorOperationSessionBinding session;
            private CharacterHandleContinuation character;
            private object map, logics, worldObjects;
            private Transform worldRoot, altarTransform;
            private GameObject altarObject, guiObject, zoneObject;
            private Vector3 altarPosition;
            private long altarId;
            private string altarType, zoneId;
            private bool host;

            internal Binding(PrayCraftGUI gui, WorldGameObject altar, object opened)
            { Gui = gui; Altar = altar; Generation = opened; }

            internal bool Capture()
            {
                if (Resources == null || Quality == null || Selected == null || Blocked == null ||
                    ResourceSelected == null || ResourceRecipe == null || Gui == null || Altar == null) return false;
                game = MainGame.me; save = game?.save; player = game?.player; playerData = player?.data;
                coop = OnlineCoopManager.Instance; transport = SteamP2PManager.Instance;
                host = coop?.IsHost == true;
                map = save?.map; logics = save?.game_logics; worldObjects = WorldMap.objs;
                worldRoot = game?.world_root; elements = GUIElements.me;
                Menu = Resources.GetValue(Gui) as ResourceBasedCraftGUI;
                altarTransform = Altar.transform; altarObject = Altar.gameObject;
                guiObject = Gui.gameObject; altarId = Altar.unique_id; altarType = Altar.obj_id;
                if (altarTransform == null) return false;
                altarPosition = altarTransform.position;
                if (!RootsCurrent(false) || transport == null || !transport.TryGetStateReceiverSession(out session) ||
                    !RootsCurrent(false) || !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                        out var handle, out var resolved, out _) || !ReferenceEquals(resolved, player) ||
                    handle.SteamId != session.LocalActorSteamId || !RootsCurrent(false) ||
                    !SteamIdCharacterResolver.TryCapture(handle, out character, out _) || !Current(false)) return false;
                Zone = Altar.GetMyWorldZone();
                if (!Current(false) || Zone == null) return false;
                zoneId = Zone.id; zoneObject = Zone.gameObject;
                return ZoneCurrent() && Current(false);
            }

            internal bool Current(bool shown)
            {
                if (!RootsCurrent(shown) || session == null || character == null ||
                    host != (session.HostSteamId == session.LocalActorSteamId) ||
                    !transport.IsStateReceiverSessionBound(session) || !RootsCurrent(shown) ||
                    !SteamIdCharacterResolver.TryResume(character, out var handle, out _) ||
                    handle.SteamId != session.LocalActorSteamId || !RootsCurrent(shown) ||
                    !SteamIdCharacterResolver.TryResolveLocalWorldObject(handle, out var resolved, out _) ||
                    !ReferenceEquals(resolved, player) || !RootsCurrent(shown) ||
                    !transport.IsStateReceiverSessionBound(session) || !RootsCurrent(shown) ||
                    // Local resolution verifies the Steam account and may call
                    // out. Recheck admission after that last external lookup.
                    !SteamIdCharacterResolver.TryResume(character, out var finalHandle, out _) ||
                    finalHandle.SteamId != session.LocalActorSteamId || !RootsCurrent(shown))
                { Invalid = true; return false; }
                return true;
            }

            private bool RootsCurrent(bool shown)
            {
                if (Invalid || !ReferenceEquals(generation, Generation) || game == null ||
                    !ReferenceEquals(MainGame.me, game) || !MainGame.game_started || MainGame.game_starting ||
                    GameLoadSync.Instance?.IsWaitingForSync == true || save == null || !ReferenceEquals(game.save, save) ||
                    player == null || playerData == null || !ReferenceEquals(game.player, player) ||
                    !ReferenceEquals(player.data, playerData) || map == null || !ReferenceEquals(save.map, map) ||
                    logics == null || !ReferenceEquals(save.game_logics, logics) || worldObjects == null ||
                    !ReferenceEquals(WorldMap.objs, worldObjects) || worldRoot == null || !ReferenceEquals(game.world_root, worldRoot) ||
                    coop == null || !ReferenceEquals(OnlineCoopManager.Instance, coop) || !coop.IsOnlineCoopEnabled || coop.IsHost != host ||
                    transport == null || !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    elements == null || !ReferenceEquals(GUIElements.me, elements) || !ReferenceEquals(game.gui_elements, elements) ||
                    Gui == null || guiObject == null || !ReferenceEquals(Gui.gameObject, guiObject) ||
                    !ReferenceEquals(elements.pray_craft, Gui) || Menu == null || !ReferenceEquals(Resources.GetValue(Gui), Menu) ||
                    !ReferenceEquals(Menu.gameObject, guiObject) || Altar == null || Altar.is_removed || altarObject == null ||
                    !ReferenceEquals(Altar.gameObject, altarObject) || !ReferenceEquals(Altar.transform, altarTransform) ||
                    Altar.unique_id != altarId ||
                    !string.Equals(Altar.obj_id, altarType, StringComparison.Ordinal) || !SamePosition(altarTransform.position, altarPosition) ||
                    (shown && (!Menu.is_shown || !Menu.isActiveAndEnabled || !Gui.isActiveAndEnabled ||
                        !ReferenceEquals(Menu.GetCrafteryWGO(), Altar))) || Invalid || !ReferenceEquals(generation, Generation))
                { Invalid = true; return false; }
                return true;
            }

            internal bool ZoneCurrent()
            {
                if (Zone == null || zoneObject == null || !ReferenceEquals(Zone.gameObject, zoneObject) ||
                    !string.Equals(Zone.id, zoneId, StringComparison.Ordinal) ||
                    !ReferenceEquals(Altar.GetMyWorldZone(), Zone) || Invalid || !ReferenceEquals(generation, Generation))
                { Invalid = true; return false; }
                return true;
            }
        }

        private sealed class Selection
        {
            private readonly Binding binding;
            internal readonly Item Item;
            internal readonly CraftDefinition Prayer;
            private readonly CraftDefinition resourceRecipe;
            private readonly string itemId, prayerId, resourceRecipeId;
            private readonly int amount;
            private readonly float cachedQuality;

            internal Selection(Binding binding)
            {
                this.binding = binding;
                Item = Selected.GetValue(binding.Gui) as Item;
                Prayer = binding.Gui.pray_craft;
                resourceRecipe = ResourceRecipe.GetValue(binding.Menu) as CraftDefinition;
                itemId = Item?.id; amount = Item?.value ?? 0;
                prayerId = Prayer?.id; resourceRecipeId = resourceRecipe?.id;
                cachedQuality = (float)Quality.GetValue(binding.Gui);
            }

            internal bool Current() => Item != null && amount > 0 && !string.IsNullOrEmpty(itemId) &&
                Prayer != null && !string.IsNullOrEmpty(prayerId) && resourceRecipe != null &&
                !string.IsNullOrEmpty(resourceRecipeId) && Finite(cachedQuality) &&
                ReferenceEquals(Selected.GetValue(binding.Gui), Item) && ReferenceEquals(ResourceSelected.GetValue(binding.Menu), Item) &&
                ReferenceEquals(binding.Gui.pray_craft, Prayer) && ReferenceEquals(ResourceRecipe.GetValue(binding.Menu), resourceRecipe) &&
                string.Equals(Item.id, itemId, StringComparison.Ordinal) && Item.value == amount &&
                string.Equals(Prayer.id, prayerId, StringComparison.Ordinal) &&
                string.Equals(resourceRecipe.id, resourceRecipeId, StringComparison.Ordinal) &&
                (float)Quality.GetValue(binding.Gui) == cachedQuality;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool SamePosition(Vector3 a, Vector3 b) => a.x == b.x && a.y == b.y && a.z == b.z;
        private static FieldInfo Field(Type type, string name) =>
            type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    }
}
