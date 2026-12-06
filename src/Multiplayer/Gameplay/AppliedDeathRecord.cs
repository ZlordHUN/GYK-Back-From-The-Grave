using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>One applied personal death, persisted with the campaign's death verdicts.</summary>
    public readonly struct AppliedDeathRecord : IEquatable<AppliedDeathRecord>
    {
        public AppliedDeathRecord(ulong victimSteamId, int deathCounter, ulong nonce)
        {
            VictimSteamId = victimSteamId;
            DeathCounter = deathCounter;
            Nonce = nonce;
        }

        public ulong VictimSteamId { get; }
        public int DeathCounter { get; }
        public ulong Nonce { get; }

        public bool Equals(AppliedDeathRecord other) =>
            VictimSteamId == other.VictimSteamId && DeathCounter == other.DeathCounter && Nonce == other.Nonce;

        public override bool Equals(object obj) => obj is AppliedDeathRecord other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)(VictimSteamId ^ (VictimSteamId >> 32));
                hash = hash * 397 ^ DeathCounter;
                hash = hash * 397 ^ (int)(Nonce ^ (Nonce >> 32));
                return hash;
            }
        }
    }
}
