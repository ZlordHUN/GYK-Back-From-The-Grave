using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Bounded reasons why an initial Steam-lobby roster could not be frozen or
    /// no longer matches its frozen admission snapshot.
    /// </summary>
    internal enum FrozenLobbyAdmissionRosterFailure
    {
        None,
        InvalidIdentity,
        MissingSnapshot,
        SnapshotReadFailed,
        InvalidMember,
        DuplicateMember,
        CapacityExceeded,
        UnstableSnapshot,
        RequiredMemberMissing,
        RosterChanged
    }

    /// <summary>
    /// Immutable, bounded membership snapshot used only while a client prepares
    /// its initial lobby admission. Retries must match this exact set; they cannot
    /// silently adopt a newly joined member or forget a departed one.
    /// </summary>
    internal sealed class FrozenLobbyAdmissionRoster
    {
        public const int MaximumMembers = 4;

        private readonly HashSet<ulong> members;
        private readonly ulong[] orderedMembers;

        private FrozenLobbyAdmissionRoster(HashSet<ulong> members)
        {
            this.members = new HashSet<ulong>(members);
            orderedMembers = new ulong[this.members.Count];
            this.members.CopyTo(orderedMembers);
            Array.Sort(orderedMembers);
        }

        public int Count => orderedMembers.Length;

        public static bool TryCreate(
            IEnumerable<ulong> initialSnapshot,
            IEnumerable<ulong> confirmedSnapshot,
            ulong localActorSteamId,
            ulong expectedOwnerSteamId,
            out FrozenLobbyAdmissionRoster roster,
            out FrozenLobbyAdmissionRosterFailure failure)
        {
            roster = null;
            if (localActorSteamId == 0UL || expectedOwnerSteamId == 0UL ||
                localActorSteamId == expectedOwnerSteamId)
            {
                failure = FrozenLobbyAdmissionRosterFailure.InvalidIdentity;
                return false;
            }

            if (!TryNormalize(
                    initialSnapshot,
                    out HashSet<ulong> initial,
                    out failure) ||
                !TryNormalize(
                    confirmedSnapshot,
                    out HashSet<ulong> confirmed,
                    out failure))
            {
                return false;
            }

            if (!initial.SetEquals(confirmed))
            {
                failure = FrozenLobbyAdmissionRosterFailure.UnstableSnapshot;
                return false;
            }
            if (!initial.Contains(localActorSteamId) ||
                !initial.Contains(expectedOwnerSteamId))
            {
                failure = FrozenLobbyAdmissionRosterFailure.RequiredMemberMissing;
                return false;
            }

            roster = new FrozenLobbyAdmissionRoster(initial);
            failure = FrozenLobbyAdmissionRosterFailure.None;
            return true;
        }

        public bool Matches(
            IEnumerable<ulong> candidateSnapshot,
            out FrozenLobbyAdmissionRosterFailure failure)
        {
            if (!TryNormalize(
                    candidateSnapshot,
                    out HashSet<ulong> candidate,
                    out failure))
            {
                return false;
            }
            if (!members.SetEquals(candidate))
            {
                failure = FrozenLobbyAdmissionRosterFailure.RosterChanged;
                return false;
            }

            failure = FrozenLobbyAdmissionRosterFailure.None;
            return true;
        }

        public ulong[] CopyMemberSteamIds()
        {
            return (ulong[])orderedMembers.Clone();
        }

        private static bool TryNormalize(
            IEnumerable<ulong> source,
            out HashSet<ulong> normalized,
            out FrozenLobbyAdmissionRosterFailure failure)
        {
            normalized = new HashSet<ulong>();
            if (source == null)
            {
                failure = FrozenLobbyAdmissionRosterFailure.MissingSnapshot;
                return false;
            }

            try
            {
                foreach (ulong member in source)
                {
                    if (member == 0UL)
                    {
                        normalized.Clear();
                        failure =
                            FrozenLobbyAdmissionRosterFailure.InvalidMember;
                        return false;
                    }
                    if (!normalized.Add(member))
                    {
                        normalized.Clear();
                        failure =
                            FrozenLobbyAdmissionRosterFailure.DuplicateMember;
                        return false;
                    }
                    if (normalized.Count > MaximumMembers)
                    {
                        normalized.Clear();
                        failure =
                            FrozenLobbyAdmissionRosterFailure.CapacityExceeded;
                        return false;
                    }
                }
            }
            catch (Exception)
            {
                normalized.Clear();
                failure = FrozenLobbyAdmissionRosterFailure.SnapshotReadFailed;
                return false;
            }

            if (normalized.Count == 0)
            {
                failure = FrozenLobbyAdmissionRosterFailure.MissingSnapshot;
                return false;
            }

            failure = FrozenLobbyAdmissionRosterFailure.None;
            return true;
        }
    }
}
