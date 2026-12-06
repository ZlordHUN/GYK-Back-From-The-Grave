using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    // One bounded admitted roster's shared snapshot/event fences, retained across
    // component and subscription resets for the exact application tuple only.
    // The host-issued world generation is part of the tuple: any activation,
    // retirement or replacement retires the outgoing counter, every accepted
    // sender mark and the baseline-digest fences.
    internal sealed class CraftSequenceState
    {
        private readonly ActorOperationSessionBinding session;
        private readonly ulong worldGenerationId;
        internal ulong WorldGenerationId => worldGenerationId;
        internal readonly CraftAuthorityIdentityState AuthorityIds = new CraftAuthorityIdentityState();
        internal readonly CraftCompletionReplayState CompletionReplay = new CraftCompletionReplayState();
        internal CraftSync.CraftBaselineLifetime BaselineLifetime;
        internal CraftAcceptedStationTargets AcceptedStationTargets;
        internal uint NextSequence { get; private set; }
        internal readonly Dictionary<ulong, uint> Received = new Dictionary<ulong, uint>();
        private const int MaxReceivedBaselineOffers = 4096;
        private readonly Dictionary<ulong, Dictionary<uint, byte[]>> receivedBaselineDigests =
            new Dictionary<ulong, Dictionary<uint, byte[]>>();

        internal CraftSequenceState(ActorOperationSessionBinding session,
            ulong worldGenerationId)
        {
            this.session = session;
            this.worldGenerationId = worldGenerationId;
        }

        internal bool MatchesSession(ActorOperationSessionBinding other) => session != null && other != null &&
            session.LobbyId == other.LobbyId && session.HostSteamId == other.HostSteamId &&
            session.Epoch == other.Epoch && session.LocalActorSteamId == other.LocalActorSteamId &&
            session.Role == other.Role;

        internal bool Matches(ActorOperationSessionBinding other, ulong otherWorldGenerationId) =>
            MatchesSession(other) && worldGenerationId == otherWorldGenerationId;

        // Snapshots commit only after guarded queue admission. Events reserve
        // before dispatch and keep that reservation even when dispatch fails.
        internal bool TryAdvance(uint expected)
        {
            if (expected != NextSequence || expected == uint.MaxValue) return false;
            NextSequence++;
            return true;
        }

        internal bool CanAccept(ulong sender, uint sequence) => sender != 0 &&
            (!Received.TryGetValue(sender, out var previous) || sequence > previous);
        internal void RecordAccepted(ulong sender, uint sequence) { Received[sender] = sequence; }

        // A released sender restarts its counter at zero and reuses sequence
        // numbers with different baseline digests, so both per-sender fences
        // would lock its next incarnation out until the old mark is passed.
        // Retiring them admits that sender exactly like a never-seen one.
        // Station revisions and completion replay reservations are kept on
        // purpose: an old lease revision must never match a later grant.
        internal void ForgetPeer(ulong sender)
        {
            if (sender == 0) return;
            Received.Remove(sender);
            receivedBaselineDigests.Remove(sender);
        }

        internal bool TryGetReceivedBaselineDigest(ulong sender, uint sequence, out byte[] digest)
        {
            digest = null;
            return receivedBaselineDigests.TryGetValue(sender, out var bySequence) &&
                bySequence.TryGetValue(sequence, out digest);
        }

        internal bool CanRecordReceivedBaseline(ulong sender, uint sequence) => sender != 0 &&
            (!receivedBaselineDigests.TryGetValue(sender, out var bySequence) ||
             bySequence.ContainsKey(sequence) || bySequence.Count < MaxReceivedBaselineOffers);

        internal bool RecordReceivedBaseline(ulong sender, uint sequence, byte[] digest)
        {
            if (digest == null || digest.Length != 32 || !CanRecordReceivedBaseline(sender, sequence))
                return false;
            if (!receivedBaselineDigests.TryGetValue(sender, out var bySequence))
                receivedBaselineDigests[sender] = bySequence = new Dictionary<uint, byte[]>();
            if (bySequence.TryGetValue(sequence, out byte[] prior))
                return SameDigest(prior, digest);
            bySequence.Add(sequence, (byte[])digest.Clone());
            return true;
        }

        private static bool SameDigest(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != 32 || right.Length != 32)
                return false;
            int mismatch = 0;
            for (int index = 0; index < 32; index++) mismatch |= left[index] ^ right[index];
            return mismatch == 0;
        }
    }
}
