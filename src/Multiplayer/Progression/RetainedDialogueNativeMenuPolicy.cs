using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The exact identity and lifetime rules for the one native answer menu.
    /// The game GUI remains a boundary, but registration, generation binding,
    /// same-owner scene matching, and exact retirement are production policy.
    /// </summary>
    internal sealed class RetainedDialogueNativeMenuPolicy
    {
        internal sealed class Lifetime
        {
            internal Lifetime(
                object menu,
                ulong ownerSteamId,
                object ownerActor,
                ulong generation,
                string[] answerIds)
            {
                Menu = menu;
                OwnerSteamId = ownerSteamId;
                OwnerActor = ownerActor;
                Generation = generation;
                AnswerIds = answerIds;
            }

            internal object Menu { get; }
            internal ulong OwnerSteamId { get; }
            internal object OwnerActor { get; }
            internal ulong Generation { get; }
            internal IReadOnlyList<string> AnswerIds { get; }
        }

        private Lifetime current;

        internal RetainedDialogueNativeMenuPolicy()
        {
            ReadOnlyAnswerLifetime = new RemoteDialoguePresentationLifetime(
                (left, right) => ReferenceEquals(left, right));
        }

        internal Lifetime Current => current;
        internal RemoteDialoguePresentationLifetime ReadOnlyAnswerLifetime { get; }
        internal object Menu => current?.Menu;
        internal ulong OwnerSteamId => current?.OwnerSteamId ?? 0UL;
        internal object OwnerActor => current?.OwnerActor;
        internal ulong Generation => current?.Generation ?? 0UL;
        internal IReadOnlyList<string> AnswerIds => current?.AnswerIds;

        internal bool Register(
            object menu,
            ulong ownerSteamId,
            object ownerActor,
            ulong generation,
            IReadOnlyList<string> answerIds)
        {
            if (menu == null || ownerSteamId == 0UL || ownerActor == null ||
                generation > SteamP2PManager.MaximumDialogueMenuGeneration ||
                answerIds == null || answerIds.Count == 0 || answerIds.Count > 64)
            {
                return false;
            }

            var frozenAnswerIds = new string[answerIds.Count];
            for (int i = 0; i < answerIds.Count; i++)
            {
                string answerId = answerIds[i];
                if (string.IsNullOrEmpty(answerId) || answerId.Length > 1024)
                    return false;
                frozenAnswerIds[i] = answerId;
            }

            current = new Lifetime(
                menu,
                ownerSteamId,
                ownerActor,
                generation,
                frozenAnswerIds);
            return true;
        }

        /// <summary>
        /// Bind a native generation-zero candidate to an incoming owner menu
        /// only when its exact GUI, current admission, and answer snapshot still
        /// match. The canonical actor reference is returned for downstream
        /// exact-token operations; a fresh context from the same current
        /// admission is never installed as a replacement token.
        /// </summary>
        internal bool TryBindGeneration(
            object exactMenu,
            ulong ownerSteamId,
            CharacterActorContext ownerActor,
            CharacterActorContext admittedOwnerActor,
            ulong generation,
            IReadOnlyList<string> advertisedAnswerIds,
            out CharacterActorContext canonicalOwnerActor)
        {
            canonicalOwnerActor = null;
            Lifetime candidate = current;
            if (candidate == null || exactMenu == null ||
                !ReferenceEquals(candidate.Menu, exactMenu) ||
                ownerSteamId == 0UL || ownerActor == null ||
                admittedOwnerActor == null || generation == 0UL ||
                generation > SteamP2PManager.MaximumDialogueMenuGeneration ||
                candidate.OwnerActor is not CharacterActorContext candidateActor ||
                candidateActor.SteamId != ownerSteamId ||
                ownerActor.SteamId != ownerSteamId ||
                admittedOwnerActor.SteamId != ownerSteamId ||
                !candidateActor.IsSameCurrentAdmissionAs(ownerActor) ||
                !admittedOwnerActor.IsSameCurrentAdmissionAs(ownerActor) ||
                (candidate.OwnerSteamId != 0UL &&
                 candidate.OwnerSteamId != ownerSteamId) ||
                (candidate.Generation != 0UL &&
                 candidate.Generation != generation) ||
                !MatchesAnswers(candidate.AnswerIds, advertisedAnswerIds))
            {
                return false;
            }

            current = new Lifetime(
                candidate.Menu,
                ownerSteamId,
                candidateActor,
                generation,
                Copy(candidate.AnswerIds));
            canonicalOwnerActor = candidateActor;
            return true;
        }

        internal bool IsSceneFor(
            ulong ownerSteamId,
            CharacterActorContext actor)
        {
            Lifetime candidate = current;
            CharacterActorContext ownerActor =
                candidate?.OwnerActor as CharacterActorContext;
            return candidate != null && ownerSteamId != 0UL && actor != null &&
                   ownerActor != null &&
                   candidate.OwnerSteamId == ownerSteamId &&
                   ownerActor.SteamId == ownerSteamId &&
                   actor.SteamId == ownerSteamId &&
                   ownerActor.IsSameCurrentAdmissionAs(actor);
        }

        internal bool IsCurrent(
            object exactMenu,
            ulong ownerSteamId,
            CharacterActorContext actor,
            ulong generation)
        {
            Lifetime candidate = current;
            return candidate != null && exactMenu != null &&
                   ReferenceEquals(candidate.Menu, exactMenu) &&
                   candidate.OwnerSteamId == ownerSteamId &&
                   ReferenceEquals(candidate.OwnerActor, actor) &&
                   candidate.Generation == generation &&
                   ownerSteamId != 0UL && actor != null &&
                   actor.SteamId == ownerSteamId &&
                   actor.TryResume(
                       out SteamIdCharacterHandle handle,
                       out CharacterHandleFailure _) &&
                   handle != null && handle.SteamId == ownerSteamId;
        }

        internal bool TryRetireReadOnlyAnswerForCurrentAdmission(
            ulong ownerSteamId,
            CharacterActorContext incomingActor,
            ulong generation,
            object exactPresentation,
            out CharacterActorContext canonicalActor,
            out RemoteDialoguePresentationLease retired)
        {
            canonicalActor = null;
            retired = null;
            RemoteDialoguePresentationLease lease =
                ReadOnlyAnswerLifetime.Current;
            CharacterActorContext leaseActor =
                lease?.Actor as CharacterActorContext;
            if (lease == null || leaseActor == null || incomingActor == null ||
                ownerSteamId == 0UL || generation == 0UL ||
                lease.OwnerSteamId != ownerSteamId ||
                lease.Generation != generation ||
                incomingActor.SteamId != ownerSteamId ||
                leaseActor.SteamId != ownerSteamId ||
                !leaseActor.IsSameCurrentAdmissionAs(incomingActor) ||
                !ReadOnlyAnswerLifetime.IsCurrent(
                    ownerSteamId,
                    leaseActor,
                    generation,
                    exactPresentation) ||
                !ReadOnlyAnswerLifetime.TryRetire(lease))
            {
                return false;
            }

            canonicalActor = leaseActor;
            retired = lease;
            return true;
        }

        /// <summary>
        /// Retirement deliberately requires the stored actor token itself,
        /// not merely equal Steam/session counters. It may release a stale
        /// record's exact native menu, but cannot retire a successor.
        /// </summary>
        internal bool TryRetireExact(
            ulong ownerSteamId,
            object exactOwnerActor,
            ulong generation,
            out Lifetime retired)
        {
            retired = current;
            if (retired == null || ownerSteamId == 0UL ||
                exactOwnerActor == null ||
                retired.OwnerSteamId != ownerSteamId ||
                !ReferenceEquals(retired.OwnerActor, exactOwnerActor) ||
                retired.Generation != generation)
            {
                retired = null;
                return false;
            }

            current = null;
            return true;
        }

        internal bool TryRetireExactOwner(
            ulong ownerSteamId,
            CharacterActorContext exactOwnerActor,
            out Lifetime retired)
        {
            retired = current;
            if (retired == null || ownerSteamId == 0UL ||
                exactOwnerActor == null ||
                retired.OwnerSteamId != ownerSteamId ||
                !ReferenceEquals(retired.OwnerActor, exactOwnerActor))
            {
                retired = null;
                return false;
            }

            current = null;
            return true;
        }

        internal void Reset()
        {
            current = null;
        }

        private static bool MatchesAnswers(
            IReadOnlyList<string> actual,
            IReadOnlyList<string> expected)
        {
            if (actual == null || expected == null || actual.Count == 0 ||
                actual.Count != expected.Count)
            {
                return false;
            }

            for (int i = 0; i < actual.Count; i++)
            {
                if (!string.Equals(
                        actual[i],
                        expected[i],
                        StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private static string[] Copy(IReadOnlyList<string> values)
        {
            var copy = new string[values.Count];
            for (int i = 0; i < values.Count; i++)
                copy[i] = values[i];
            return copy;
        }
    }
}
