using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Owns one pause hold for the exact host or member world it captured. External pause changes
    /// during the hold update the pause state to restore later, while the game remains paused for the
    /// save cut. The Harmony pause hook calls <see cref="TryCaptureExternalPauseIntent"/>.
    /// </summary>
    internal sealed class HostWorldPauseFreezeController
    {
        private static HostWorldPauseFreezeController active;

        private readonly Func<bool> isPaused;
        private readonly Action<bool> setPaused;
        private readonly Func<bool> isCapturedContextCurrent;
        private bool held;
        private bool applyingOwnedPause;
        private bool externalPauseIntent;

        internal HostWorldPauseFreezeController(Func<bool> readPause,
            Action<bool> writePause, Func<bool> capturedContextCurrent)
        {
            isPaused = readPause ?? throw new ArgumentNullException(nameof(readPause));
            setPaused = writePause ?? throw new ArgumentNullException(nameof(writePause));
            isCapturedContextCurrent = capturedContextCurrent ??
                throw new ArgumentNullException(nameof(capturedContextCurrent));
        }

        internal bool IsHeld => held;

        internal bool TryEnter(out string refusal)
        {
            refusal = "the captured game session is no longer current";
            if (held || !IsContextCurrent()) return false;

            HostWorldPauseFreezeController prior = active;
            if (prior != null && prior.held)
            {
                if (prior.IsContextCurrent())
                {
                    refusal = "another save cut already holds the game pause";
                    return false;
                }
                // A successor world cannot be held by a freeze whose exact owner went away. Its
                // Release sees the stale fence and therefore cannot alter the successor's pause.
                prior.Release();
            }

            externalPauseIntent = isPaused();
            held = true;
            active = this;
            try
            {
                if (!isPaused()) ApplyOwnedPause(true);
            }
            catch
            {
                held = false;
                if (ReferenceEquals(active, this)) active = null;
                refusal = "the captured game could not be paused";
                return false;
            }
            refusal = string.Empty;
            return true;
        }

        internal void Release()
        {
            if (!held) return;
            held = false;
            if (ReferenceEquals(active, this)) active = null;

            if (!IsContextCurrent()) return;
            bool desired = externalPauseIntent;
            if (isPaused() != desired) setPaused(desired);
        }

        /// <summary>
        /// Records an external pause or unpause while keeping this exact world frozen. Returns true
        /// when the Harmony prefix must skip the native transition.
        /// </summary>
        internal static bool TryCaptureExternalPauseIntent(bool requestedPause)
        {
            HostWorldPauseFreezeController owner = active;
            if (owner == null || !owner.held || owner.applyingOwnedPause ||
                !owner.IsContextCurrent())
                return false;
            owner.externalPauseIntent = requestedPause;
            return true;
        }

        /// <summary>Returns the native target's decision for the Harmony prefix.</summary>
        internal static bool ShouldRunPauseChange(bool requestedPause)
            => !TryCaptureExternalPauseIntent(requestedPause);

        private void ApplyOwnedPause(bool paused)
        {
            applyingOwnedPause = true;
            try { setPaused(paused); }
            finally { applyingOwnedPause = false; }
        }

        private bool IsContextCurrent()
        {
            try { return isCapturedContextCurrent(); }
            catch (Exception) { return false; }
        }
    }
}
