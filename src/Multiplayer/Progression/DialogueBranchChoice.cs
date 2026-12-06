using System;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One accepted local menu choice, used only to attribute a native internal
    /// function to its exact dialogue branch. This is not mutation authority,
    /// a persisted receipt, or permission to start a cinematic.
    /// </summary>
    internal sealed class DialogueBranchChoice
    {
        internal const int MaximumIdentifierLength = 256;
        private bool bound;
        private volatile bool cancelled;

        private DialogueBranchChoice(
            object menu,
            ulong menuOwner,
            ulong generation,
            string answerId,
            CharacterActorContext chooser,
            object saveIdentity)
        {
            Menu = menu;
            MenuOwnerSteamId = menuOwner;
            MenuGeneration = generation;
            AnswerId = answerId;
            Actor = chooser;
            SaveIdentity = saveIdentity;
        }

        public object Menu { get; }
        public ulong MenuOwnerSteamId { get; }
        public ulong MenuGeneration { get; }
        public string AnswerId { get; }
        public CharacterActorContext Actor { get; }
        public object SaveIdentity { get; }
        public bool IsCancelled => cancelled;

        public static bool TryCreate(
            object menu,
            object currentMenu,
            ulong menuOwner,
            ulong generation,
            string answerId,
            CharacterActorContext chooser,
            ulong localSteamId,
            object saveIdentity,
            out DialogueBranchChoice choice)
        {
            choice = null;
            if (menu == null || !object.ReferenceEquals(menu, currentMenu) ||
                menuOwner == 0UL || menuOwner != localSteamId ||
                generation == 0UL || !IsValidIdentifier(answerId) ||
                saveIdentity == null || !IsCurrentActor(chooser, localSteamId))
            {
                return false;
            }

            choice = new DialogueBranchChoice(
                menu, menuOwner, generation, answerId, chooser, saveIdentity);
            return true;
        }

        public bool TryBind(
            object source,
            object graph,
            string scriptName,
            string identifier,
            object currentSave,
            double now,
            out DialogueBranchCandidate candidate)
        {
            candidate = null;
            if (cancelled || bound || source == null || graph == null ||
                !IsValidIdentifier(scriptName) ||
                !string.Equals(identifier, AnswerId, StringComparison.Ordinal) ||
                !object.ReferenceEquals(currentSave, SaveIdentity) ||
                !IsFiniteNonNegative(now) ||
                !IsCurrentActor(Actor, MenuOwnerSteamId) || cancelled)
            {
                return false;
            }

            bound = true;
            candidate = new DialogueBranchCandidate(
                this, source, graph, scriptName + ":" + identifier, now);
            return true;
        }

        public void Cancel()
        {
            cancelled = true;
        }

        internal static bool IsCurrentActor(
            CharacterActorContext actor,
            ulong localSteamId)
        {
            if (actor == null || localSteamId == 0UL ||
                actor.SteamId != localSteamId ||
                !actor.TryEnter(
                    out CharacterActorScope scope,
                    out CharacterHandleFailure _))
            {
                return false;
            }

            using (scope)
                return scope.SteamId == localSteamId;
        }

        private static bool IsValidIdentifier(string value)
        {
            return !string.IsNullOrEmpty(value) &&
                   value.Length <= MaximumIdentifierLength;
        }

        internal static bool IsFiniteNonNegative(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value) &&
                   value >= 0.0;
        }
    }

    /// <summary>
    /// Passive presentation attribution. The caller must still observe a native
    /// cinematic transition and validate its live source/session before use.
    /// </summary>
    internal sealed class DialogueBranchCandidate
    {
        internal DialogueBranchCandidate(
            DialogueBranchChoice choice,
            object source,
            object graph,
            string scriptName,
            double capturedAt)
        {
            Choice = choice;
            Source = source;
            Graph = graph;
            ScriptName = scriptName;
            CapturedAt = capturedAt;
        }

        public DialogueBranchChoice Choice { get; }
        public object Source { get; }
        public object Graph { get; }
        public string ScriptName { get; }
        public CharacterActorContext Actor => Choice.Actor;
        public object SaveIdentity => Choice.SaveIdentity;
        public double CapturedAt { get; }

        public bool CanPromote(
            object source,
            object graph,
            object save,
            ulong localSteamId,
            double now,
            double ttl)
        {
            if (Choice.IsCancelled ||
                !object.ReferenceEquals(Source, source) ||
                !object.ReferenceEquals(Graph, graph) ||
                !object.ReferenceEquals(SaveIdentity, save) ||
                !DialogueBranchChoice.IsFiniteNonNegative(now) ||
                !DialogueBranchChoice.IsFiniteNonNegative(ttl))
            {
                return false;
            }

            double elapsed = now - CapturedAt;
            return DialogueBranchChoice.IsFiniteNonNegative(elapsed) &&
                   elapsed <= ttl &&
                   DialogueBranchChoice.IsCurrentActor(Actor, localSteamId) &&
                   !Choice.IsCancelled;
        }
    }
}
