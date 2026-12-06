using System;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Speech emitted by a keeper's own interaction is not a line in whichever
    /// shared NPC conversation happens to be active. Keep this catalog deliberately
    /// narrow: verified interaction refusals are independent of shared dialogue.
    /// Same-key InfoBoxes and genuine shared dialogue retain their native policy.
    /// </summary>
    internal static class ContextualSpeechPresentation
    {
        private sealed class ActorOwned { }

        // Use native object identity, not speaker IDs (many bubbles per keeper) or
        // Unity instance IDs (recycled). Weak keys also cover missed destruction on
        // scene unload. Session resets intentionally do not erase a still-visible
        // bubble's intrinsic classification and turn it into shared dialogue.
        private static readonly ConditionalWeakTable<SpeechBubbleGUI, ActorOwned>
            actorOwnedBubbles =
                new ConditionalWeakTable<SpeechBubbleGUI, ActorOwned>();

        internal static bool IsActorOwnedMessage(
            string text,
            SpeechBubbleGUI.SpeechBubbleType type,
            bool isPlayer)
        {
            if (isPlayer)
            {
                // Teleport's locked hatch; WGO.CheckIfDisabledInTutorial (Think)
                // and BaseCharacterComponent.ShowDisabledInteractionBubble (Talk).
                return (type == SpeechBubbleGUI.SpeechBubbleType.Think &&
                        string.Equals(text, "hatch_closed", StringComparison.Ordinal)) ||
                       ((type == SpeechBubbleGUI.SpeechBubbleType.Think ||
                         type == SpeechBubbleGUI.SpeechBubbleType.Talk) &&
                        string.Equals(text, "disabled_interactions", StringComparison.Ordinal));
            }

            // on_enter_mortuary_gd_zone's no-body branch ends after this one
            // line; npc_bishop's moving branch likewise never starts dialogue.
            return type == SpeechBubbleGUI.SpeechBubbleType.Talk &&
                (string.Equals(text, "skull_3_fail", StringComparison.Ordinal) ||
                 string.Equals(text, "bishop_on_way", StringComparison.Ordinal));
        }

        internal static void Register(SpeechBubbleGUI bubble, bool actorOwned)
        {
            if (ReferenceEquals(bubble, null)) return;
            actorOwnedBubbles.Remove(bubble);
            if (actorOwned)
                actorOwnedBubbles.Add(bubble, new ActorOwned());
        }

        internal static bool IsActorOwnedBubble(SpeechBubbleGUI bubble)
        {
            return !ReferenceEquals(bubble, null) &&
                actorOwnedBubbles.TryGetValue(bubble, out ActorOwned _);
        }

        internal static void Forget(SpeechBubbleGUI bubble)
        {
            if (!ReferenceEquals(bubble, null)) actorOwnedBubbles.Remove(bubble);
        }
    }
}
