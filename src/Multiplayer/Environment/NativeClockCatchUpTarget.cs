using System;
using System.Reflection;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Pins the native receivers used by one clock catch-up. This guards mod
    /// continuations, not the internal callbacks of vanilla OnEndOfDay.
    /// </summary>
    internal sealed class NativeClockCatchUpTarget : IClockCatchUpTarget
    {
        private static MethodInfo onEndOfDayMethod;
        private readonly Func<bool> isAuthorized, isStillAuthorized;
        private readonly Func<bool> timeSyncFieldCoverageCurrent;
        private readonly MainGame game;
        private readonly GameSave save;
        private readonly WorldGameObject player;
        private readonly Item playerData;
        private readonly QuestSystem quests;
        private readonly object world, savedMap, worldRoot;
        private readonly TimeOfDay clock;
        private readonly EnvironmentEngine environment;
        private readonly EnvironmentEngine.EnvironmentEngineData environmentData;
        private readonly GUIElements gameGui, globalGui;
        private readonly HUD gameHud, hud;

        private NativeClockCatchUpTarget(Func<bool> authorized, Func<bool> stillAuthorized,
            Func<bool> timeSyncFieldCoverageCurrent)
        {
            isAuthorized = authorized; isStillAuthorized = stillAuthorized;
            // This is a separate passive schema fence, not another root or
            // authority query. Network clock capture supplies the exact
            // TimeSyncMessage guard; legacy local callers leave it null.
            this.timeSyncFieldCoverageCurrent = timeSyncFieldCoverageCurrent;
            // Freeze native campaign roots before singleton/authorization lookups.
            game = MainGame.me; save = game?.save; player = game?.player; playerData = player?.data;
            quests = save?.quests; world = WorldMap.objs; savedMap = save?.map; worldRoot = game?.world_root;
            gameGui = game?.gui_elements; gameHud = gameGui?.hud;
            clock = TimeOfDay.me; environment = EnvironmentEngine.me; environmentData = environment?.data;
            globalGui = GUIElements.me; hud = globalGui?.hud;
        }

        internal static bool TryCapture(Func<bool> isAuthorized, Func<bool> isStillAuthorized,
            out NativeClockCatchUpTarget target, Func<bool> timeSyncFieldCoverageCurrent = null)
        {
            target = null;
            if (isAuthorized == null || isStillAuthorized == null) return false;
            if (!CampaignSaveFieldBoundary.EnsureCoverage(MainGame.me?.save)) return false;
            try
            {
                var candidate = new NativeClockCatchUpTarget(isAuthorized, isStillAuthorized,
                    timeSyncFieldCoverageCurrent);
                if (!candidate.IsCurrent()) return false;
                target = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        public bool IsCurrent()
        {
            try { return IsStillBound() && isAuthorized() && IsStillBound(); }
            catch (Exception) { return false; }
        }

        public bool IsStillBound()
        {
            try { return NativeRootsCurrent() && isStillAuthorized() && NativeRootsCurrent(); }
            catch (Exception) { return false; }
        }

        private bool NativeRootsCurrent()
        {
            if (!CampaignSaveFieldBoundary.EnsureCoverage(save)) return false;
            // These singleton getters may resolve a missing Unity object. Read
            // them before the final campaign-reference checks, not afterwards.
            var liveClock = TimeOfDay.me;
            var liveEnvironment = EnvironmentEngine.me;
            var liveGui = GUIElements.me;
            bool current = MainGame.game_started && game != null && save != null && player != null && playerData != null &&
                quests != null && world != null && clock != null && environment != null && environmentData != null &&
                gameGui != null && globalGui != null && ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game.save, save) && ReferenceEquals(game.player, player) &&
                ReferenceEquals(player.data, playerData) && ReferenceEquals(save.quests, quests) &&
                ReferenceEquals(WorldMap.objs, world) && ReferenceEquals(save.map, savedMap) &&
                ReferenceEquals(game.world_root, worldRoot) && ReferenceEquals(liveClock, clock) &&
                ReferenceEquals(liveEnvironment, environment) && ReferenceEquals(environment.data, environmentData) &&
                ReferenceEquals(game.gui_elements, gameGui) && ReferenceEquals(gameGui.hud, gameHud) &&
                ReferenceEquals(liveGui, globalGui) && ReferenceEquals(globalGui.hud, hud);
            // Keep this passive verdict after every callback-capable singleton
            // getter and reference read. A schema revocation in the final GUI
            // getter must stop the next native setter/replay before it writes.
            return current && (timeSyncFieldCoverageCurrent == null || timeSyncFieldCoverageCurrent());
        }

        public bool SameWorld(IClockCatchUpTarget other) => other is NativeClockCatchUpTarget native &&
            ReferenceEquals(game, native.game) && ReferenceEquals(save, native.save);

        internal float CurrentTimeK => clock.GetTimeK();

        public int Day
        {
            get => save.day;
            set { RequireBound(); save.day = value; }
        }

        public void ReplayDay()
        {
            RequireBound();
            if (onEndOfDayMethod == null)
                onEndOfDayMethod = AccessTools.Method(typeof(EnvironmentEngine), "OnEndOfDay");
            if (onEndOfDayMethod == null)
                throw new MissingMethodException(typeof(EnvironmentEngine).FullName, "OnEndOfDay");
            RequireBound();
            // Vanilla increments day before its HUD/quest/weather/vendor/quality
            // effects. Neither reflection failure nor a partial native exception
            // authorizes an additional increment or replay of that day's effects.
            onEndOfDayMethod.Invoke(environment, null);
        }

        public void SetTime(float timeK) { RequireBound(); clock.SetTimeK(timeK); }
        public void RefreshWeather() { RequireBound(); environment.UpdateWeather(); }
        public void RefreshHud() { RequireBound(); if (hud != null) hud.Update(); }
        public void ReportFailure(string message) =>
            CoopMod.Logger.LogWarning("[GameTimeSync] " + message);

        private void RequireBound()
        {
            if (!IsStillBound()) throw new InvalidOperationException("Native clock catch-up target is no longer current.");
        }
    }
}
