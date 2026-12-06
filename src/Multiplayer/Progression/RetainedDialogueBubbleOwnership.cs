using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Records only the native bubble created inside the selected retained
    /// owner's authenticated actor scope. This is separate from ambient speech
    /// relay bookkeeping so an owner's own native scene keeps native input.
    /// </summary>
    internal static class RetainedDialogueBubbleOwnership
    {
        internal sealed class Token
        {
            internal Token(
                RetainedDialogueRecord record,
                CharacterActorContext actor)
            {
                Record = record;
                Actor = actor;
            }

            internal RetainedDialogueRecord Record { get; }
            internal CharacterActorContext Actor { get; }
        }

        private static readonly ConditionalWeakTable<SpeechBubbleGUI, Token>
            owners = new ConditionalWeakTable<SpeechBubbleGUI, Token>();
        private static readonly object gate = new object();

        internal static Token Register(
            SpeechBubbleGUI bubble,
            RetainedDialogueRecord record,
            CharacterActorContext actor)
        {
            if (ReferenceEquals(bubble, null) || record == null || actor == null)
                return null;

            var token = new Token(record, actor);
            lock (gate)
            {
                owners.Remove(bubble);
                owners.Add(bubble, token);
            }
            return token;
        }

        internal static Token Capture(SpeechBubbleGUI bubble)
        {
            if (ReferenceEquals(bubble, null))
                return null;

            lock (gate)
            {
                return owners.TryGetValue(bubble, out Token token)
                    ? token
                    : null;
            }
        }

        internal static bool IsOwnedBy(
            SpeechBubbleGUI bubble,
            RetainedDialogueRecord record,
            CharacterActorContext actor)
        {
            if (ReferenceEquals(bubble, null) || record == null || actor == null)
                return false;

            lock (gate)
            {
                return owners.TryGetValue(bubble, out Token token) &&
                       ReferenceEquals(token.Record, record) &&
                       token.Actor != null &&
                       token.Actor.IsSameCurrentAdmissionAs(actor) &&
                       !record.IsReleased;
            }
        }

        /// <summary>
        /// Removes only the registration observed before native destruction.
        /// Reentrant destruction may install a successor token on the same
        /// native reference; the stale postfix must leave that token intact.
        /// </summary>
        internal static bool ForgetExact(
            SpeechBubbleGUI bubble,
            Token exactToken)
        {
            if (ReferenceEquals(bubble, null) || exactToken == null)
                return false;

            lock (gate)
            {
                if (!owners.TryGetValue(bubble, out Token current) ||
                    !ReferenceEquals(current, exactToken))
                {
                    return false;
                }

                return owners.Remove(bubble);
            }
        }
    }
}
