using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    public static class OnlineLightingPatches
    {
        private static bool loggedActive;

        // Forces indoor scenes onto the dynamic time-of-day lighting path while online.
        // DISABLED (again, as in June 2026): it replaces the game's own indoor
        // lighting with the outdoor daylight curve, so a daytime house is lit at full
        // brightness, and it makes the native renderer recalculate the indoor
        // scene's lighting and shadows every frame. Indoor scenes keep the game's
        // intended lighting; flip to true only if the time-of-day match is required.
        internal static bool IndoorLightingSyncEnabled = false;

        /// <summary>
        /// One <see cref="TimeOfDay.Update"/> invocation's lighting override.
        /// The preset flags, effect and accepted application session belong to
        /// this call. Apply revalidates the session, world, engine, preset and
        /// effect immediately before each write group, so a replaced engine,
        /// preset or effect and a revoked session cannot inherit this call's
        /// intent. The finalizer restores the exact captured preset once on the
        /// success, skipped and thrown paths; restoration is cleanup of this
        /// call's own write, not new authorization, and is therefore not gated
        /// on the session still being current.
        /// </summary>
        internal sealed class LightingOverrideScope
        {
            private readonly EnvironmentPreset preset;
            private readonly EnvironmentEngine engine;
            private readonly UnityEngine.Object effect;
            private readonly OnlineCoopManager online;
            private readonly SteamLobbyManager lobby;
            private readonly ActorOperationSessionBinding session;
            private readonly MainGame game;
            private readonly GameSave save;
            private readonly Transform worldRoot;
            private readonly bool lightOverride, ambientLightOverride, lightSpritesOverride,
                forceStaticTime, forceShadowsAlpha, forceLightIntensity,
                forceGlobalShadowsAlpha;
            private bool restored;
            private bool presetFlagsChanged;

            internal LightingOverrideScope(
                OnlineCoopManager online, SteamLobbyManager lobby,
                ActorOperationSessionBinding session, MainGame game, GameSave save,
                Transform worldRoot, EnvironmentEngine engine,
                UnityEngine.Object effect, EnvironmentPreset preset)
            {
                this.online = online;
                this.lobby = lobby;
                this.session = session;
                this.game = game;
                this.save = save;
                this.worldRoot = worldRoot;
                this.engine = engine;
                this.effect = effect;
                this.preset = preset;
                lightOverride = preset.light_override;
                ambientLightOverride = preset.ambient_light_override;
                lightSpritesOverride = preset.light_sprites_override;
                forceStaticTime = preset.force_static_time;
                forceShadowsAlpha = preset.force_shadows_alpha;
                forceLightIntensity = preset.force_light_intensity;
                forceGlobalShadowsAlpha = preset.force_global_shadows_alpha;
            }

            /// <summary>
            /// True only while this scope's accepted session, world, engine and
            /// preset are all still the live ones. Every value is passive: no
            /// Steam account/owner query or callback-capable native read runs
            /// here, so the predicate is safe immediately before each write.
            /// </summary>
            private bool AuthorityCurrent()
            {
                if (!SteamManager.Initialized) return false;

                OnlineCoopManager currentOnline = OnlineCoopManager.Instance;
                if (currentOnline == null || !ReferenceEquals(currentOnline, online) ||
                    !currentOnline.IsOnlineCoopEnabled || session == null ||
                    currentOnline.IsHost !=
                        (session.Role == ActorOperationSessionRole.Host))
                    return false;

                SteamLobbyManager currentLobby = SteamLobbyManager.Instance;
                if (currentLobby == null || !ReferenceEquals(currentLobby, lobby) ||
                    !currentLobby.IsInLobby ||
                    currentLobby.CurrentLobbyID.m_SteamID != session.LobbyId)
                    return false;

                if (!ActorOperationSession.TryGetCurrent(
                        session.LobbyId,
                        session.LocalActorSteamId,
                        session.HostSteamId,
                        out ActorOperationSessionBinding current,
                        out _) ||
                    !ReferenceEquals(current, session))
                    return false;

                MainGame currentGame = MainGame.me;
                return MainGame.game_started && currentGame != null &&
                    ReferenceEquals(currentGame, game) &&
                    ReferenceEquals(currentGame.save, save) &&
                    ReferenceEquals(currentGame.world_root, worldRoot) &&
                    worldRoot != null &&
                    ReferenceEquals(EnvironmentEngine.me, engine) && engine != null &&
                    engine.data != null &&
                    engine.data.state == EnvironmentEngine.State.Inside &&
                    ReferenceEquals(EnvironmentEngine.cur_preset, preset) &&
                    preset != null;
            }

            private bool EffectCurrent() =>
                effect != null && ReferenceEquals(engine.lut_effect_timeofday, effect);

            /// <summary>
            /// Writes the preset/effect override when the captured authority and
            /// target are still current. Returns true when the preset flags were
            /// cleared and the finalizer therefore owns their restoration. A
            /// replaced engine, preset or session refuses before the first flag
            /// write; a replaced or missing effect only skips the effect write.
            /// </summary>
            internal bool Apply()
            {
                if (restored || !AuthorityCurrent()) return false;

                // Mark ownership before the write group so a partial failure
                // still reaches cleanup. A refused scope never reaches this
                // point, so Restore cannot overwrite later preset state with
                // values captured by a scope that made no change.
                presetFlagsChanged = preset.light_override ||
                    preset.ambient_light_override || preset.light_sprites_override ||
                    preset.force_static_time || preset.force_shadows_alpha ||
                    preset.force_light_intensity || preset.force_global_shadows_alpha;
                preset.light_override = false;
                preset.ambient_light_override = false;
                preset.light_sprites_override = false;
                preset.force_static_time = false;
                preset.force_shadows_alpha = false;
                preset.force_light_intensity = false;
                preset.force_global_shadows_alpha = false;

                // The flag writes can reenter native code. Recheck the exact
                // engine, preset and effect before forcing the effect; only
                // the instance this invocation validated may be enabled.
                if (!AuthorityCurrent() || !EffectCurrent() ||
                    !(effect is Behaviour behaviour))
                    return true;
                behaviour.enabled = true;
                return true;
            }

            /// <summary>
            /// Idempotently undoes this scope's own preset-flag write. The exact
            /// captured preset is restored even when the session or the current
            /// preset changed: skipping that would strand a shared preset asset
            /// with stripped lighting flags.
            /// </summary>
            internal void Restore()
            {
                if (restored) return;
                restored = true;
                if (!presetFlagsChanged || preset == null) return;
                preset.light_override = lightOverride;
                preset.ambient_light_override = ambientLightOverride;
                preset.light_sprites_override = lightSpritesOverride;
                preset.force_static_time = forceStaticTime;
                preset.force_shadows_alpha = forceShadowsAlpha;
                preset.force_light_intensity = forceLightIntensity;
                preset.force_global_shadows_alpha = forceGlobalShadowsAlpha;
            }

        }

        [HarmonyPatch(typeof(TimeOfDay), "Update")]
        [HarmonyPrefix]
        internal static void TimeOfDay_Update_Prefix(out LightingOverrideScope __state)
        {
            __state = null;
            if (!TryCaptureLightingOverrideScope(out LightingOverrideScope scope)) return;
            __state = scope;
            scope.Apply();
        }

        [HarmonyPatch(typeof(TimeOfDay), "Update")]
        [HarmonyFinalizer]
        internal static Exception TimeOfDay_Update_Finalizer(Exception __exception,
            LightingOverrideScope __state)
        {
            // The finalizer owns restoration: it runs when the original throws,
            // and a separate postfix would only restore a second time.
            __state?.Restore();
            return __exception;
        }

        /// <summary>
        /// Resolves the exact online indoor-lighting target once. The accepted
        /// application session, world identities and the engine/preset/effect
        /// are pinned before the first write and compared again before each
        /// write group, never lazily re-created after those checks.
        /// </summary>
        private static bool TryCaptureLightingOverrideScope(
            out LightingOverrideScope scope)
        {
            scope = null;
            if (!IndoorLightingSyncEnabled || !SteamManager.Initialized) return false;

            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled) return false;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            CSteamID lobbyId = lobby?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobby == null || !lobby.IsInLobby || lobbyId == CSteamID.Nil)
                return false;

            if (!ActorOperationSession.TryGetLobbyBinding(
                    lobbyId.m_SteamID,
                    out ActorOperationSessionBinding session) ||
                session == null || session.LocalActorSteamId == 0UL ||
                session.HostSteamId == 0UL ||
                onlineCoop.IsHost !=
                    (session.Role == ActorOperationSessionRole.Host) ||
                !ActorOperationSession.TryGetCurrent(
                    session.LobbyId,
                    session.LocalActorSteamId,
                    session.HostSteamId,
                    out ActorOperationSessionBinding current,
                    out _) ||
                !ReferenceEquals(current, session))
                return false;

            MainGame game = MainGame.me;
            if (!MainGame.game_started || game == null) return false;
            GameSave save = game.save;
            Transform worldRoot = game.world_root;
            if (save == null || worldRoot == null) return false;

            EnvironmentEngine engine = EnvironmentEngine.me;
            if (engine == null || engine.data == null ||
                engine.data.state != EnvironmentEngine.State.Inside) return false;

            EnvironmentPreset preset = EnvironmentEngine.cur_preset;
            if (preset == null || preset.name == null ||
                !preset.name.StartsWith("inside", StringComparison.OrdinalIgnoreCase))
                return false;

            // Resolve the force-enabled effect only after the session, world,
            // state and preset proof, and pin it for this invocation.
            scope = new LightingOverrideScope(
                onlineCoop, lobby, session, game, save, worldRoot,
                engine, engine.lut_effect_timeofday, preset);
            if (!loggedActive)
            {
                loggedActive = true;
                CoopMod.Logger.LogInfo(
                    "[OnlineLighting] Indoor lighting follows synced time while online " +
                    $"(preset='{preset.name}')");
            }
            return true;
        }
    }
}
