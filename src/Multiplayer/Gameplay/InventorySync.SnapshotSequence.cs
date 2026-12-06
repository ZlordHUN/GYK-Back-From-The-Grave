using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private sealed class RetainedSnapshotSequence
        {
            internal ulong LobbyId;
            internal ulong HostSteamId;
            internal ulong Epoch;
            internal ulong ActorSteamId;
            internal ActorOperationSessionRole Role;
            internal uint Next;

            internal bool Matches(ActorOperationSessionBinding session) =>
                session != null && LobbyId == session.LobbyId &&
                HostSteamId == session.HostSteamId && Epoch == session.Epoch &&
                ActorSteamId == session.LocalActorSteamId && Role == session.Role;
        }

        private static readonly object SnapshotSequenceGate = new object();
        private static RetainedSnapshotSequence retainedSnapshotSequence;

        private bool TryAdoptOutgoingSnapshotSequence(
            ActorOperationSessionBinding session)
        {
            if (session == null || session.LobbyId == 0UL ||
                session.HostSteamId == 0UL || session.Epoch == 0UL ||
                session.LocalActorSteamId == 0UL)
                return false;

            lock (SnapshotSequenceGate)
            {
                if (retainedSnapshotSequence == null)
                {
                    retainedSnapshotSequence = CreateSnapshotSequenceScope(
                        session, nextSequence);
                }
                else if (!retainedSnapshotSequence.Matches(session))
                {
                    // A new application actor/session gets a fresh counter.
                    // A component recreated for the same binding reuses the
                    // retained counter below.
                    retainedSnapshotSequence = CreateSnapshotSequenceScope(
                        session, 0U);
                }
                nextSequence = retainedSnapshotSequence.Next;
                return true;
            }
        }

        private bool TryCommitOutgoingSnapshotSequence(
            ActorOperationSessionBinding session,
            uint expectedCurrent,
            uint next)
        {
            lock (SnapshotSequenceGate)
            {
                if (retainedSnapshotSequence == null ||
                    !retainedSnapshotSequence.Matches(session) ||
                    nextSequence != expectedCurrent ||
                    retainedSnapshotSequence.Next != expectedCurrent ||
                    expectedCurrent == uint.MaxValue || next != expectedCurrent + 1U)
                    return false;
                retainedSnapshotSequence.Next = next;
                nextSequence = next;
                return true;
            }
        }

        private void ResetOutgoingSnapshotSequenceForEnableSync()
        {
            nextSequence = 0U;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport != null &&
                transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session))
                TryAdoptOutgoingSnapshotSequence(session);
        }

        private static RetainedSnapshotSequence CreateSnapshotSequenceScope(
            ActorOperationSessionBinding session,
            uint next) => new RetainedSnapshotSequence
        {
            LobbyId = session.LobbyId,
            HostSteamId = session.HostSteamId,
            Epoch = session.Epoch,
            ActorSteamId = session.LocalActorSteamId,
            Role = session.Role,
            Next = next
        };

        internal static void ClearSnapshotSequenceRetentionForTests()
        {
            lock (SnapshotSequenceGate)
                retainedSnapshotSequence = null;
        }
    }
}
