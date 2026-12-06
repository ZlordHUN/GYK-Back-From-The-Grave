using System;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Applies the native zero-HP death to the local player on demand for the
    /// <c>/kill</c> command.
    ///
    /// Every peer owns its own player, so a kill is always a local native action:
    /// the command issuer dies here, and a remote target is killed by its own
    /// client after the host authorizes the request. This reaches the same state
    /// the damage path reaches — <c>hp</c> at zero with the pre-zero-HP activity
    /// running — but it is deliberately not routed through armour or temporary
    /// invulnerability, because a debug kill that silently does nothing would be
    /// worse than useless. The activity itself is the vanilla one, so the dying
    /// animation, the death dialog, penalties, respawn and every existing
    /// ownership guard in <see cref="PlayerDeathTransition"/> still apply.
    /// </summary>
    internal static class LocalPlayerKill
    {
        // The vanilla update clears this latch immediately after it runs the
        // zero-HP activity. Writing it here keeps the component's next update from
        // running the same activity a second time. The private field name is
        // already a pinned dependency of this project's Harmony patches.
        private static readonly FieldInfo ZeroHpLatch = typeof(HPActionComponent).GetField(
            "_hp_was_positive",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private static bool applying;

        /// <summary>
        /// Kill the local player. <paramref name="refusal"/> describes why nothing
        /// happened when this returns false.
        /// </summary>
        internal static bool TryApply(out KillRefusal refusal, out string detail)
            => TryApply(out refusal, out detail, out _);

        /// <summary>
        /// Kill the local player and report whether a native death started. A
        /// call can return false and still leave a started death behind, when the
        /// native activity throws after it began. <paramref name="deathStarted"/>
        /// is true only then, and never for a refusal.
        /// </summary>
        internal static bool TryApply(out KillRefusal refusal, out string detail, out bool deathStarted)
        {
            deathStarted = false;
            if (applying)
                return Fail(KillRefusal.DeathInProgress, out refusal, out detail);
            applying = true;
            try { return TryApplyCore(null, out refusal, out detail, out deathStarted); }
            finally { applying = false; }
        }

        /// <summary>
        /// Apply a slash-command kill to the exact local actor captured by the
        /// command dispatcher. The receipt is checked before and between native
        /// operations so a replacement local actor is never selected implicitly.
        /// </summary>
        internal static bool TryApply(
            DebugCommandTargetReceipt target,
            out KillRefusal refusal,
            out string detail)
            => TryApply(target, out refusal, out detail, out _);

        internal static bool TryApply(
            DebugCommandTargetReceipt target,
            out KillRefusal refusal,
            out string detail,
            out bool deathStarted)
        {
            deathStarted = false;
            if (applying)
                return Fail(KillRefusal.DeathInProgress, out refusal, out detail);
            applying = true;
            try { return TryApplyCore(target, out refusal, out detail, out deathStarted); }
            finally { applying = false; }
        }

        private static bool TryApplyCore(
            DebugCommandTargetReceipt expectedTarget,
            out KillRefusal refusal,
            out string detail,
            out bool deathStarted)
        {
            refusal = KillRefusal.None;
            detail = string.Empty;
            deathStarted = false;

            if (expectedTarget != null &&
                (!expectedTarget.IsLocalTarget || !expectedTarget.IsCurrent()))
                return Fail(KillRefusal.NoLocalCharacter, out refusal, out detail);

            MainGame game = expectedTarget?.Game ?? MainGame.me;
            if (!MainGame.game_started || game?.save == null)
                return Fail(KillRefusal.GameNotReady, out refusal, out detail);
            GameSave save = expectedTarget?.Save ?? game.save;

            WorldGameObject player = expectedTarget?.TargetPlayer;
            if ((expectedTarget == null &&
                 !DebugChatCommands.TryResolveCommandLocalPlayer(out player)) ||
                player?.components?.character == null ||
                !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, save) ||
                !ReferenceEquals(game.player, player) ||
                (expectedTarget != null &&
                 (!ReferenceEquals(expectedTarget.LocalPlayer, player) ||
                  !ReferenceEquals(expectedTarget.TargetCharacter, player.components.character))))
            {
                return Fail(KillRefusal.NoLocalCharacter, out refusal, out detail);
            }

            if (player.is_dead)
                return Fail(KillRefusal.AlreadyDead, out refusal, out detail);

            if (player.dont_update || !player.components.character.control_enabled)
                return Fail(KillRefusal.SequenceInProgress, out refusal, out detail);

            if (GameLoadSync.Instance?.IsWaitingForSync == true)
                return Fail(KillRefusal.SequenceInProgress, out refusal, out detail);

            if (PlayerDeathTransition.IsLocalDeathPending)
                return Fail(KillRefusal.DeathInProgress, out refusal, out detail);

            if (SyncBehaviour.GlobalRemoteApplyActive)
                return Fail(KillRefusal.RemoteApplyActive, out refusal, out detail);

            var data = player.data;
            var components = player.components;
            var character = components.character;
            var hpComponent = components.hp;
            float previousHp = player.hp;
            if (float.IsNaN(previousHp) || float.IsInfinity(previousHp) || previousHp <= 0f)
                return Fail(KillRefusal.AlreadyDead, out refusal, out detail);

            // Native setters and animation callbacks may replace the world or
            // character. Never continue a command on the replacement instance.
            Func<bool> current = () => MainGame.game_started && game != null && player != null &&
                (expectedTarget == null || expectedTarget.IsCurrent()) &&
                ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
                ReferenceEquals(game.player, player) && ReferenceEquals(player.data, data) &&
                ReferenceEquals(player.components, components) &&
                ReferenceEquals(components.character, character) &&
                ReferenceEquals(components.hp, hpComponent);
            if (!current())
                return Fail(KillRefusal.NoLocalCharacter, out refusal, out detail);

            try
            {
                // The lethal value vanilla's own update writes before the activity,
                // then the activity itself. `PlayerDeathTransition` admits it only
                // for the exact local character and the current session, so a death
                // that the existing ownership guards refuse stops here.
                player.hp = 0f;
                if (!current() || SyncBehaviour.GlobalRemoteApplyActive ||
                    player.dont_update || !character.control_enabled || player.hp != 0f ||
                    GameLoadSync.Instance?.IsWaitingForSync == true)
                {
                    RestoreUnstartedKill(player, previousHp, current);
                    return Fail(KillRefusal.SequenceInProgress, out refusal, out detail);
                }
                player.DoPreZeroHPActivity();
                if (current() && (player.is_dead || PlayerDeathTransition.IsLocalDeathPending))
                {
                    ClearZeroHpLatch(player);
                    deathStarted = true;
                    return true;
                }
            }
            catch (Exception ex)
            {
                // Native activity may start dying and then throw. Preserve that
                // partial death but consume its latch to avoid starting it again
                // on the next HP-component update.
                deathStarted = current() && (player.is_dead || PlayerDeathTransition.IsLocalDeathPending);
                if (deathStarted)
                    ClearZeroHpLatch(player);
                else
                    RestoreUnstartedKill(player, previousHp, current);
                refusal = KillRefusal.NotApplied;
                detail = ex.Message;
                CoopMod.Logger.LogWarning(
                    $"[KillCommand] Native zero-HP activity failed: {ex}");
                return false;
            }

            RestoreUnstartedKill(player, previousHp, current);
            refusal = KillRefusal.NotApplied;
            detail = "the native death did not start";
            CoopMod.Logger.LogWarning(
                "[KillCommand] Native zero-HP activity produced no death; the " +
                "death transition refused it");
            return false;
        }

        // Restore only our own unconsumed lethal write. Never undo a started
        // death, a different HP write, or touch a replaced actor/world.
        private static void RestoreUnstartedKill(WorldGameObject player, float previousHp, Func<bool> current)
        {
            if (!current() || player.is_dead || PlayerDeathTransition.IsLocalDeathPending || player.hp != 0f)
                return;
            try { player.hp = previousHp; }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[KillCommand] Could not restore refused kill HP: {ex.Message}");
            }
        }

        private static bool Fail(
            KillRefusal value,
            out KillRefusal refusal,
            out string detail)
        {
            refusal = value;
            detail = KillCommandPolicy.Describe(value);
            return false;
        }

        private static void ClearZeroHpLatch(WorldGameObject player)
        {
            HPActionComponent hp = player?.components?.hp;
            if (hp == null || ZeroHpLatch == null)
                return;

            try
            {
                ZeroHpLatch.SetValue(hp, false);
            }
            catch (Exception ex)
            {
                // Only a repeated native activity follows, and the death is already
                // running, so this must never fail the kill.
                CoopMod.Logger.LogWarning(
                    $"[KillCommand] Could not clear the zero-HP latch: {ex.Message}");
            }
        }
    }
}
