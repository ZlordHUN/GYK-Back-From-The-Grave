using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Patches
{
    internal enum DeferredDialogueOpType
    {
        Advance,
        Choice
    }

    internal sealed class DeferredDialogueOp
    {
        private readonly string[] menuAnswerIds;

        private DeferredDialogueOp(
            DeferredDialogueOpType type,
            ulong menuOwnerSteamId,
            CharacterActorContext menuOwnerActor,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText,
            CharacterActorContext choiceActor,
            string[] answerIds)
        {
            Type = type;
            MenuOwnerSteamId = menuOwnerSteamId;
            MenuOwnerActor = menuOwnerActor;
            MenuGeneration = menuGeneration;
            ChoiceIndex = choiceIndex;
            ChoiceText = choiceText;
            ChoiceActor = choiceActor;
            menuAnswerIds = answerIds ?? new string[0];
        }

        public DeferredDialogueOpType Type { get; }
        public ulong MenuOwnerSteamId { get; }
        public CharacterActorContext MenuOwnerActor { get; }
        public ulong MenuGeneration { get; }
        public int ChoiceIndex { get; }
        public string ChoiceText { get; }
        public CharacterActorContext ChoiceActor { get; }
        public int MenuAnswerIdCount => menuAnswerIds.Length;

        public string GetMenuAnswerId(int index)
        {
            return index >= 0 && index < menuAnswerIds.Length
                ? menuAnswerIds[index]
                : null;
        }

        public static DeferredDialogueOp CreateAdvance()
        {
            return new DeferredDialogueOp(
                DeferredDialogueOpType.Advance,
                0UL,
                null,
                0UL,
                -1,
                null,
                null,
                null);
        }

        public static bool TryCreateChoice(
            ulong menuOwnerSteamId,
            CharacterActorContext menuOwnerActor,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText,
            CharacterActorContext choiceActor,
            IList<string> answerIds,
            out DeferredDialogueOp op)
        {
            op = null;
            if (menuOwnerSteamId == 0UL || menuOwnerActor == null ||
                menuOwnerActor.SteamId != menuOwnerSteamId ||
                menuGeneration == 0UL ||
                choiceIndex < 0 ||
                string.IsNullOrEmpty(choiceText) || choiceActor == null ||
                answerIds == null ||
                answerIds.Count == 0 || answerIds.Count > 64 ||
                choiceIndex >= answerIds.Count)
            {
                return false;
            }

            var copiedAnswerIds = new string[answerIds.Count];
            for (int i = 0; i < answerIds.Count; i++)
            {
                string answerId = answerIds[i];
                if (string.IsNullOrEmpty(answerId))
                    return false;
                copiedAnswerIds[i] = answerId;
            }
            if (!string.Equals(
                    copiedAnswerIds[choiceIndex],
                    choiceText,
                    System.StringComparison.Ordinal))
            {
                return false;
            }

            op = new DeferredDialogueOp(
                DeferredDialogueOpType.Choice,
                menuOwnerSteamId,
                menuOwnerActor,
                menuGeneration,
                choiceIndex,
                choiceText,
                choiceActor,
                copiedAnswerIds);
            return true;
        }
    }
}
