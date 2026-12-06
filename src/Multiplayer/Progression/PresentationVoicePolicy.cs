namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Maps the game's <c>SmartSpeechEngine.VoiceID</c> values to the closed
    /// <see cref="PresentationVoice"/> list and back.
    ///
    /// The command list moves every defined native value up by one, so zero
    /// stays the refused value. The native enum runs from <c>None</c> (0) to
    /// <c>EuricInBag</c> (58), then jumps to <c>Player</c> (100); its
    /// <c>Unused</c> to <c>Unused5</c> values (101 to 105) have no command
    /// value and are refused. This class is pure so a sender can refuse an
    /// unrepresentable voice before building a frame, and a suite can check the
    /// whole domain without the game's types.
    /// </summary>
    public static class PresentationVoicePolicy
    {
        /// <summary>The native value of <c>VoiceID.Player</c>.</summary>
        public const int NativePlayerVoiceId = 100;

        /// <summary>The native value of <c>VoiceID.EuricInBag</c>, the last value before the gap.</summary>
        public const int NativeLastContiguousVoiceId = 58;

        /// <summary>
        /// The command voice of one native value. False, with
        /// <see cref="PresentationVoice.None"/>, for the unlisted gap, the
        /// <c>Unused</c> values and anything outside the native domain.
        /// </summary>
        public static bool TryFromNative(int nativeVoiceId, out PresentationVoice voice)
        {
            voice = PresentationVoice.None;
            if (nativeVoiceId >= 0 && nativeVoiceId <= NativeLastContiguousVoiceId)
            {
                var candidate = (PresentationVoice)(nativeVoiceId + 1);
                if (!PresentationCommandPolicy.IsDefinedVoice(candidate))
                    return false;

                voice = candidate;
                return true;
            }

            if (nativeVoiceId == NativePlayerVoiceId)
            {
                voice = PresentationVoice.Player;
                return true;
            }

            return false;
        }

        /// <summary>
        /// The native value of one command voice. False, with zero, for
        /// <see cref="PresentationVoice.None"/> and any value that is not a
        /// listed voice.
        /// </summary>
        public static bool TryToNative(PresentationVoice voice, out int nativeVoiceId)
        {
            nativeVoiceId = 0;
            if (!PresentationCommandPolicy.IsDefinedVoice(voice))
                return false;

            if (voice == PresentationVoice.Player)
            {
                nativeVoiceId = NativePlayerVoiceId;
                return true;
            }

            int candidate = (int)voice - 1;
            if (candidate < 0 || candidate > NativeLastContiguousVoiceId)
                return false;

            nativeVoiceId = candidate;
            return true;
        }
    }
}
