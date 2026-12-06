using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The kind of exclusive presentation a peer asks to run. Zone exclusivity is
    /// per lane: two dialogues in one zone contend, a dialogue and an unrelated
    /// NPC interaction in the same zone do not.
    /// </summary>
    public enum PresentationLane : byte
    {
        /// <summary>The unset value. A claim without a lane is refused.</summary>
        None = 0,
        NpcDialogue = 1,
        Cutscene = 2,
        NpcInteraction = 3
    }

    /// <summary>
    /// What <see cref="PresentationArbitrationPolicy.Decide"/> answers for a
    /// candidate claim. Only <see cref="Grant"/>, <see cref="GrantIndependent"/>
    /// and <see cref="Supersede"/> let the candidate run.
    /// </summary>
    public enum PresentationAdmission : byte
    {
        /// <summary>
        /// Refused without a decision: the candidate, the live list or the
        /// capacity is unusable. Zero, so an unset result can never read as a
        /// grant.
        /// </summary>
        None = 0,

        /// <summary>Nothing else is live.</summary>
        Grant = 1,

        /// <summary>
        /// Other claims are live and none of them touches this one: it runs
        /// concurrently with them.
        /// </summary>
        GrantIndependent = 2,

        /// <summary>
        /// The same owner already holds this lane and target. The incumbent is
        /// kept exactly as it is; a re-send changes nothing.
        /// </summary>
        KeepIncumbentDuplicate = 3,

        /// <summary>
        /// The candidate outranks every live claim it conflicts with. The caller
        /// ends the reported incumbent and decides again.
        /// </summary>
        Supersede = 4,

        /// <summary>A conflicting live claim ranks at least as high.</summary>
        RejectConflict = 5,

        /// <summary>Independent, but the live list is full.</summary>
        RejectCapacity = 6
    }

    /// <summary>
    /// One peer's request to run, or its hold on, an exclusive presentation.
    ///
    /// A claim is a copied description, not authority: the integrating code
    /// resolves and validates the authenticated actor first and builds the claim
    /// from that. Nothing here is taken from a display name.
    /// </summary>
    public readonly struct PresentationClaim
    {
        private readonly string zoneId;
        private readonly string targetIdentity;

        public PresentationClaim(
            PeerSessionKey owner,
            PresentationLane lane,
            string zoneId,
            string targetIdentity,
            bool ownerIsHost,
            bool partyWide,
            ulong hostOrder)
        {
            Owner = owner;
            Lane = lane;
            this.zoneId = zoneId;
            this.targetIdentity = targetIdentity;
            OwnerIsHost = ownerIsHost;
            PartyWide = partyWide;
            HostOrder = hostOrder;
        }

        /// <summary>The session and admission the claim was made for.</summary>
        public PeerSessionKey Owner { get; }

        public PresentationLane Lane { get; }

        /// <summary>
        /// The world zone the presentation occupies, compared ordinally. Empty
        /// means no zone is known, and an unknown zone equals no zone: it never
        /// produces a zone conflict, not even with another unknown zone, because
        /// two players outside every named zone can be at opposite ends of the
        /// map. A presentation that must be exclusive although its zone cannot be
        /// established is claimed <see cref="PartyWide"/>.
        /// </summary>
        public string ZoneId => zoneId ?? string.Empty;

        /// <summary>
        /// What the presentation is about: the NPC's object id or custom tag, or
        /// the flow script's name. Compared ordinally and required, because a
        /// claim nobody can match cannot be arbitrated or recognised as a repeat.
        /// </summary>
        public string TargetIdentity => targetIdentity ?? string.Empty;

        /// <summary>True when the owner is the lobby host.</summary>
        public bool OwnerIsHost { get; }

        /// <summary>
        /// The presentation involves the whole party (lobby-host-executed and
        /// global scripts), so nothing else may run beside it wherever it is.
        /// </summary>
        public bool PartyWide { get; }

        /// <summary>
        /// A sequence number issued by the host, or zero when there is none.
        /// Reserved for the host-command deliverable; until then every claim
        /// carries zero and rank falls through to the host flag and Steam ID.
        /// </summary>
        public ulong HostOrder { get; }

        /// <summary>
        /// False for the default value and for any claim that could not be
        /// arbitrated: no valid owner, an undeclared lane, no target, or an
        /// identity longer than <see cref="PresentationArbitrationPolicy.MaxIdentityLength"/>.
        /// </summary>
        public bool IsValid =>
            Owner.IsValid &&
            PresentationArbitrationPolicy.IsDefined(Lane) &&
            TargetIdentity.Length > 0 &&
            TargetIdentity.Length <= PresentationArbitrationPolicy.MaxIdentityLength &&
            ZoneId.Length <= PresentationArbitrationPolicy.MaxIdentityLength;
    }

    /// <summary>
    /// Decides which of two presentation requests wins, and which may run side by
    /// side, without asking who arrived first.
    ///
    /// Dialogue, cutscene and NPC-interaction state used to be one global slot
    /// each, so a second player's request overwrote or was dropped depending on
    /// packet timing, and each machine could settle on a different winner. Once
    /// that state is per peer, every machine has to answer two questions the same
    /// way: do these two requests touch each other, and if so, whose stands.
    /// Arrival order differs per machine, so it is never an input here. Rank is
    /// made only of values every machine holds identically: the host's sequence
    /// number, who the host is, and the Steam ID.
    ///
    /// This class only decides. It holds no claims, reads no clock, and changes
    /// nothing; the caller owns the live list and applies the answer.
    /// </summary>
    public static class PresentationArbitrationPolicy
    {
        /// <summary>
        /// The defensive size of a live-claim list, matching the other peer-keyed
        /// collections of the mod (dialogue menu actors, observed control owners).
        /// </summary>
        public const int DefaultMaxLiveClaims = 16;

        /// <summary>
        /// Hard ceiling on the capacity a caller may declare. Every decision
        /// scans the whole list, which is only reasonable while it stays small.
        /// </summary>
        public const int HardMaxLiveClaims = 64;

        /// <summary>
        /// Longest zone or target identity a claim may carry. Identities reach a
        /// claim from peers; a bound keeps every comparison cheap and refuses
        /// text no object id, custom tag or script name comes close to.
        /// </summary>
        public const int MaxIdentityLength = 256;

        /// <summary>
        /// Exhaustive on purpose: a lane added to the enum is refused until it is
        /// listed here, and a byte cast from elsewhere is never a lane.
        /// </summary>
        public static bool IsDefined(PresentationLane lane)
        {
            switch (lane)
            {
                case PresentationLane.NpcDialogue:
                case PresentationLane.Cutscene:
                case PresentationLane.NpcInteraction:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// True when the two claims cannot run at the same time. Symmetric.
        ///
        /// False is a promise of independence, so it is only given when it can be
        /// shown: an unusable claim conflicts with everything. One owner never
        /// conflicts with itself, because a player's own presentations follow
        /// one another on that player's machine (an interaction opening a
        /// dialogue with the same NPC) and are not rivals. "Itself" is the exact
        /// admission: a claim left behind by an earlier admission of the same
        /// account is a different owner and is arbitrated like anyone else's.
        ///
        /// Otherwise two claims conflict when either involves the whole party,
        /// when they are about the same target in any lane, or when they are in
        /// the same lane and the same known zone. Different targets in different
        /// zones, or in different lanes, are independent.
        /// </summary>
        public static bool Conflicts(PresentationClaim a, PresentationClaim b)
        {
            if (!a.IsValid || !b.IsValid)
                return true;
            if (a.Owner == b.Owner)
                return false;
            if (a.PartyWide || b.PartyWide)
                return true;
            if (string.Equals(a.TargetIdentity, b.TargetIdentity, StringComparison.Ordinal))
                return true;

            return a.Lane == b.Lane &&
                   a.ZoneId.Length > 0 &&
                   string.Equals(a.ZoneId, b.ZoneId, StringComparison.Ordinal);
        }

        /// <summary>
        /// Rank order: negative when <paramref name="a"/> wins over
        /// <paramref name="b"/>, positive when it loses, zero only when the two
        /// claims are equal in every field.
        ///
        /// The order is lexicographic, which is what makes it transitive: a
        /// usable claim before an unusable one; then the lower non-zero host
        /// sequence, a sequenced claim before an unsequenced one; then the host
        /// before a client; then the lower Steam ID. Those are the same on every
        /// machine, and two different peers always differ in Steam ID, so every
        /// machine ranks two peers' claims identically.
        ///
        /// The remaining steps only separate claims of one Steam account. A later
        /// admission ranks before an earlier one (session first), so a claim left
        /// behind by a previous admission cannot hold a presentation against the
        /// returning player. Generation numbers are local to each machine and are
        /// never compared across machines; only "earlier or later", which every
        /// machine agrees on, is used. Lane, target, zone and the party-wide flag
        /// complete the order so that a sort is reproducible.
        ///
        /// Local arrival time is deliberately not an input.
        /// </summary>
        public static int Compare(PresentationClaim a, PresentationClaim b)
        {
            bool aValid = a.IsValid;
            if (aValid != b.IsValid)
                return aValid ? -1 : 1;

            if (a.HostOrder != b.HostOrder)
            {
                if (a.HostOrder == 0UL)
                    return 1;
                if (b.HostOrder == 0UL)
                    return -1;
                return a.HostOrder < b.HostOrder ? -1 : 1;
            }

            if (a.OwnerIsHost != b.OwnerIsHost)
                return a.OwnerIsHost ? -1 : 1;

            if (a.Owner.SteamId != b.Owner.SteamId)
                return a.Owner.SteamId < b.Owner.SteamId ? -1 : 1;

            if (a.Owner.SessionGeneration != b.Owner.SessionGeneration)
                return a.Owner.SessionGeneration > b.Owner.SessionGeneration ? -1 : 1;
            if (a.Owner.AdmissionGeneration != b.Owner.AdmissionGeneration)
                return a.Owner.AdmissionGeneration > b.Owner.AdmissionGeneration ? -1 : 1;

            if (a.Lane != b.Lane)
                return a.Lane < b.Lane ? -1 : 1;

            int byTarget = string.CompareOrdinal(a.TargetIdentity, b.TargetIdentity);
            if (byTarget != 0)
                return byTarget < 0 ? -1 : 1;

            int byZone = string.CompareOrdinal(a.ZoneId, b.ZoneId);
            if (byZone != 0)
                return byZone < 0 ? -1 : 1;

            if (a.PartyWide != b.PartyWide)
                return a.PartyWide ? -1 : 1;

            return 0;
        }

        /// <summary>
        /// Decide what happens to <paramref name="candidate"/> given the claims
        /// that are live. Reads only its arguments and changes none of them.
        ///
        /// The answer does not depend on the order of <paramref name="live"/>:
        /// <paramref name="conflictingIndex"/> names the same claim wherever it
        /// sits. It is the kept incumbent for a duplicate, the highest-ranked
        /// conflicting claim for <see cref="PresentationAdmission.Supersede"/>
        /// and <see cref="PresentationAdmission.RejectConflict"/>, the first
        /// unusable entry when the live list is refused, and -1 otherwise.
        ///
        /// A candidate that conflicts with several live claims supersedes only
        /// when it outranks all of them, and then one is reported per call: the
        /// caller ends that claim and decides again until the answer is a grant.
        /// Because the candidate already outranked every rival, the repeats
        /// cannot end in a rejection, and a replacement never needs more room
        /// than the claims it ended. Capacity is therefore only asked of a
        /// candidate that conflicts with nothing, and a full list never evicts a
        /// live claim to make room.
        ///
        /// A rejection is a statement about the claims live now. A request that
        /// is still wanted has to be offered again when the claim that blocked it
        /// ends; without that, machines that saw the same requests in different
        /// orders can keep different sets.
        /// </summary>
        public static PresentationAdmission Decide(
            IReadOnlyList<PresentationClaim> live,
            PresentationClaim candidate,
            int maxLive,
            out int conflictingIndex)
        {
            conflictingIndex = -1;
            if (live == null ||
                maxLive < 1 ||
                maxLive > HardMaxLiveClaims ||
                live.Count > maxLive ||
                !candidate.IsValid)
            {
                return PresentationAdmission.None;
            }

            int duplicate = -1;
            int strongest = -1;
            for (int i = 0; i < live.Count; i++)
            {
                PresentationClaim incumbent = live[i];
                if (!incumbent.IsValid)
                {
                    conflictingIndex = i;
                    return PresentationAdmission.None;
                }

                if (duplicate < 0 &&
                    incumbent.Owner == candidate.Owner &&
                    incumbent.Lane == candidate.Lane &&
                    string.Equals(
                        incumbent.TargetIdentity,
                        candidate.TargetIdentity,
                        StringComparison.Ordinal))
                {
                    duplicate = i;
                }

                if (Conflicts(incumbent, candidate) &&
                    (strongest < 0 || Compare(incumbent, live[strongest]) < 0))
                {
                    strongest = i;
                }
            }

            if (duplicate >= 0)
            {
                conflictingIndex = duplicate;
                return PresentationAdmission.KeepIncumbentDuplicate;
            }

            if (strongest >= 0)
            {
                conflictingIndex = strongest;
                return Compare(candidate, live[strongest]) < 0
                    ? PresentationAdmission.Supersede
                    : PresentationAdmission.RejectConflict;
            }

            if (live.Count >= maxLive)
                return PresentationAdmission.RejectCapacity;

            return live.Count == 0
                ? PresentationAdmission.Grant
                : PresentationAdmission.GrantIndependent;
        }
    }
}
