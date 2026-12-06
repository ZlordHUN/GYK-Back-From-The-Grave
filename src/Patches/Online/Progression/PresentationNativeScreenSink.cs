using System;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The shipped screen of the first native applier: the game's letterbox tween and its screen fade,
    /// written inside a scope that the lane's own hooks read. While the scope is open, the letterbox
    /// prefix and postfix and the fade prefix return at once, so a command this machine applies
    /// neither promotes a local cinematic candidate, nor completes a local synced cutscene, nor is
    /// sent on as a frame. The scope belongs to the calling thread and is closed on every exit. The
    /// same hooks count every write that is not this sink's own, so the applier can tell that this
    /// player's own game took the screen after a presentation did.
    ///
    /// The game declines a fade while any transition plays. The sink starts its fades with a
    /// completion callback, so it knows when the transition it started is the one in the way: a
    /// reveal that meets it is kept (one place, the latest) and made when that transition ends, inside
    /// the scope. A cover that meets it, and any call that meets a transition of the game's own flow,
    /// is declined and not retried.
    ///
    /// The scene seam <see cref="IsOwnerSceneSelected"/> is the applier's question: the owner's
    /// retained scene is the one this machine shows and this player joined it, this player has no
    /// cutscene or death of its own in progress, and no mirrored script is writing the same screen.
    ///
    /// Nothing here runs until a cutscene's catalog switch is on, and no shipped row is.
    /// </summary>
    internal sealed class PresentationNativeScreenSink : IPresentationNativeScreen
    {
        private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.NonPublic;
        private const int MaximumFaultLogs = 8;

        // The game refuses a fade while another transition plays and logs an error; the sink reads the
        // same flag so a refused call is answered, not made.
        private static readonly FieldInfo PlayingTransition =
            typeof(CameraTools).GetField("_playing_transition", StaticFlags);

        [ThreadStatic]
        private static int applyingDepth;

        // Writes of this player's own game to the letterbox and the fade: the hooks count every one that
        // is not made inside the scope. They only grow, and wrap around harmlessly.
        private static int localLetterboxWrites;
        private static int localFadeWrites;
        private static int faultLogs;

        private static readonly PresentationNativeScreenSink Shared = new PresentationNativeScreenSink();

        // The fade this sink started and that has not ended yet, and the one reveal kept behind it.
        private bool ownTransitionInFlight;
        private bool ownTransitionCovers;
        private bool hasQueuedReveal;
        private float queuedSeconds;
        private byte queuedRed;
        private byte queuedGreen;
        private byte queuedBlue;
        private byte queuedAlpha;

        /// <summary>True while this thread writes the screen for a received presentation command.</summary>
        internal static bool IsApplyingPresentationCommand
        {
            get { return applyingDepth > 0; }
        }

        /// <summary>Counted by the letterbox prefix for every tween that is not this sink's own.</summary>
        internal static void NoteLocalLetterboxWrite()
        {
            localLetterboxWrites = unchecked(localLetterboxWrites + 1);
        }

        /// <summary>
        /// Counted by the fade prefix for every fade that is not this sink's own and that the game will
        /// make. A fade the game refuses (a transition is playing, or it has no transition component)
        /// changes nothing on the screen, so it is no takeover: the prefix runs before the game's own
        /// check, so this reads the same flag the game will.
        /// </summary>
        internal static void NoteLocalFadeWrite()
        {
            if (PlayingTransition == null || (bool)PlayingTransition.GetValue(null) ||
                CameraTools.transitions_fx == null)
            {
                return;
            }

            localFadeWrites = unchecked(localFadeWrites + 1);
        }

        public int LocalLetterboxWrites
        {
            get { return localLetterboxWrites; }
        }

        public int LocalFadeWrites
        {
            get { return localFadeWrites; }
        }

        /// <summary>The applier of the production receiver: this sink, the scene seam and the mod's log.</summary>
        internal static PresentationNativeApplier CreateApplier()
        {
            return new PresentationNativeApplier(
                Shared,
                IsOwnerSceneSelected,
                line => CoopMod.Logger.LogInfo(line));
        }

        /// <summary>
        /// True when the scene of <paramref name="ownerSteamId"/> and <paramref name="scriptName"/> is the
        /// one selected on this machine and this player joined it, and nothing else writes the screen: this
        /// player has no cutscene of its own open and no death in progress, and no mirrored script runs.
        /// The retained session is the one the receive path selected for exactly that authenticated sender
        /// and script, still current and live. A session that is selected but not joined (the runner is
        /// outside the scope or beyond the activation distance) is not shown here, and its screen stays
        /// the player's own.
        /// </summary>
        internal static bool IsOwnerSceneSelected(ulong ownerSteamId, string scriptName)
        {
            if (ownerSteamId == 0UL || string.IsNullOrEmpty(scriptName))
                return false;

            if (CutsceneSyncPatches.IsAuthoritativeNpcAnimationWindowActive() ||
                CutsceneSyncPatches.IsApplyingRemotePresentation ||
                PlayerDeathTransition.IsLocalDeathPending)
            {
                return false;
            }

            CutsceneSyncPatches.RemoteCutsceneSession session = CutsceneSyncPatches.CurrentRetainedRemoteCutsceneSession;
            return session != null &&
                   session.IsParticipating &&
                   session.SenderID.m_SteamID == ownerSteamId &&
                   string.Equals(session.ScriptName, scriptName, StringComparison.OrdinalIgnoreCase) &&
                   CutsceneSyncPatches.HasLiveRemoteCutsceneSession(session.SenderID);
        }

        public bool SetLetterbox(bool show)
        {
            applyingDepth++;
            try
            {
                CameraTools.TweenLetterbox(show);
                return true;
            }
            finally
            {
                applyingDepth--;
            }
        }

        public PresentationNativeStep PlayFade(bool cover, float seconds, byte red, byte green, byte blue, byte alpha)
        {
            if (PlayingTransition == null || CameraTools.transitions_fx == null)
                return PresentationNativeStep.Declined;

            if ((bool)PlayingTransition.GetValue(null))
            {
                // Only the transition this sink started can be waited for. Another one is the game's own
                // flow, which owns the screen, and a cover does not queue behind anything.
                if (!ownTransitionInFlight || cover)
                    return PresentationNativeStep.Declined;

                // A reveal already running is the reveal asked for: there is nothing to keep.
                if (!ownTransitionCovers)
                    return PresentationNativeStep.Deferred;

                hasQueuedReveal = true;
                queuedSeconds = seconds;
                queuedRed = red;
                queuedGreen = green;
                queuedBlue = blue;
                queuedAlpha = alpha;
                return PresentationNativeStep.Deferred;
            }

            return StartFade(cover, seconds, red, green, blue, alpha);
        }

        public bool RestoreLetterbox()
        {
            return SetLetterbox(false);
        }

        public PresentationNativeStep RestoreFade(float seconds, byte red, byte green, byte blue, byte alpha)
        {
            return PlayFade(false, seconds, red, green, blue, alpha);
        }

        private PresentationNativeStep StartFade(bool cover, float seconds, byte red, byte green, byte blue, byte alpha)
        {
            hasQueuedReveal = false;
            ownTransitionInFlight = true;
            ownTransitionCovers = cover;
            applyingDepth++;
            try
            {
                // No time, or none the vocabulary can carry, leaves the transition to the game's own
                // setting, which is what the initiator's fade used when it named no time.
                CameraTools.PlayFade(
                    cover,
                    OnOwnTransitionEnded,
                    seconds > 0f ? (float?)seconds : null,
                    new Color(red / 255f, green / 255f, blue / 255f, alpha / 255f));
                return PresentationNativeStep.Done;
            }
            catch
            {
                // Whether the game started the transition before it threw is what its own flag says.
                ownTransitionInFlight = PlayingTransition != null && (bool)PlayingTransition.GetValue(null);
                throw;
            }
            finally
            {
                applyingDepth--;
            }
        }

        // The game calls this when the fade this sink started has ended, after it cleared its own flag.
        // A reveal kept behind that fade is made now, so a presentation that ended mid-cover leaves the
        // screen revealed.
        private void OnOwnTransitionEnded()
        {
            ownTransitionInFlight = false;
            if (!hasQueuedReveal)
                return;

            hasQueuedReveal = false;
            try
            {
                StartFade(false, queuedSeconds, queuedRed, queuedGreen, queuedBlue, queuedAlpha);
            }
            catch (Exception ex)
            {
                if (faultLogs < MaximumFaultLogs)
                {
                    faultLogs++;
                    CoopMod.Logger.LogWarning(
                        "[PresentationNative] The queued reveal failed: " + ex.GetType().Name);
                }
            }
        }
    }
}
