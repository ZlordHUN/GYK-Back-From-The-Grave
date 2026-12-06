using System;
using System.Collections.Generic;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Why one ordinary sermon start did not win. None means it won.
    /// </summary>
    internal enum SermonStartRefusal : byte
    {
        None = 0,
        NotAdmitted = 1,
        WrongSession = 2,
        InvalidInput = 3,
        DuplicateOperation = 4,
        WeeklyLimit = 5,
        LostToEarlierStart = 6
    }

    /// <summary>
    /// One player's start in one church, as the host received it. The quality
    /// and the prayer are the values that player saw when it pressed the button.
    /// </summary>
    internal sealed class SermonStartCandidate
    {
        internal ulong ActorSteamId;
        internal bool ActorAdmitted;
        internal ulong SessionEpoch;
        internal ulong OperationId;
        internal float ChurchQuality;
        internal string PrayerCraftId;
        internal float PrayerNeedsQuality;
    }

    internal sealed class SermonStartDecision
    {
        internal ulong ActorSteamId;
        internal ulong OperationId;
        internal bool Won;
        internal SermonStartRefusal Refusal;
    }

    /// <summary>
    /// The result of one arbitration round. The winner's frozen inputs and its
    /// single success roll are the only sermon outcome the round produces.
    /// </summary>
    internal sealed class SermonStartRound
    {
        internal ulong Revision;
        internal bool HasWinner;
        internal SermonStartDecision[] Decisions;
        internal ulong WinnerActorSteamId;
        internal ulong WinnerOperationId;
        internal float FrozenChurchQuality;
        internal string FrozenPrayerCraftId;
        internal float FrozenPrayerNeedsQuality;
        internal int SuccessPercent;
        internal bool Success;
    }

    /// <summary>
    /// Host-side model of arbitration for ordinary sermon starts in one church.
    /// It is pure: it has no Unity, Steam or save access. The host's sermon
    /// start book (SermonStartBook, decision 78) calls it, one start per round.
    /// Each round, the eligible starts are ordered by the shared host-command
    /// tie-break (HostCommandTieBreak) over the church's resource key and its
    /// revision at the start of the round. Arrival order does not decide the
    /// winner. Exactly one start wins. The model still computes a success roll
    /// and the winner's frozen quality and prayer, but the wired route does not
    /// use them: the winner's own game rolls natively.
    ///
    /// The weekly scope is one ordinary sermon per campaign per bishop week,
    /// which follows the host's native prayed_this_week flag, passed in through
    /// SetPrayedThisWeek. A refused start changes nothing. A start that loses a
    /// race only records its operation ID, so the same operation cannot win later.
    /// </summary>
    internal sealed class SermonStartArbiter
    {
        private static readonly byte[] ChurchDomain =
            Encoding.ASCII.GetBytes("gkcoop.sermon.church.v1\0");

        private static readonly byte[] RollDomain =
            Encoding.ASCII.GetBytes("gkcoop.sermon.roll.v1\0");

        private readonly ulong sessionEpoch;
        private readonly HostCommandResourceKey church;
        private readonly HashSet<ulong> seenOperations = new HashSet<ulong>();
        private ulong revision = 1UL;
        private bool prayedThisWeek;

        private SermonStartArbiter(ulong sessionEpoch, HostCommandResourceKey church)
        {
            this.sessionEpoch = sessionEpoch;
            this.church = church;
        }

        /// <summary>
        /// The Craft-family key for one church. The altar's unique ID and its
        /// zone are the authority's own reading. False when either is absent.
        /// </summary>
        internal static bool TryCreateChurchKey(
            ulong altarUniqueId,
            string zoneId,
            out HostCommandResourceKey key)
        {
            key = default(HostCommandResourceKey);
            if (altarUniqueId == 0UL || string.IsNullOrEmpty(zoneId)) return false;
            byte[] zone = Encoding.UTF8.GetBytes(zoneId);
            var tuple = new byte[ChurchDomain.Length + 8 + zone.Length];
            Buffer.BlockCopy(ChurchDomain, 0, tuple, 0, ChurchDomain.Length);
            int offset = ChurchDomain.Length;
            HostCommandResources.WriteUInt64(tuple, offset, altarUniqueId);
            offset += 8;
            Buffer.BlockCopy(zone, 0, tuple, offset, zone.Length);
            return HostCommandResourceKey.TryCreate(HostCommandFamily.Craft, tuple, out key);
        }

        /// <summary>
        /// A fresh arbiter for one session and one church. False for a zero
        /// session epoch or an invalid church key; no arbiter is then made.
        /// </summary>
        internal static bool TryCreate(
            ulong sessionEpoch,
            HostCommandResourceKey church,
            out SermonStartArbiter arbiter)
        {
            arbiter = null;
            if (sessionEpoch == 0UL || !church.IsValid) return false;
            arbiter = new SermonStartArbiter(sessionEpoch, church);
            return true;
        }

        /// <summary>The church revision. It changes with every won round.</summary>
        internal ulong Revision => revision;

        /// <summary>True after a won round, until the bishop week resets it.</summary>
        internal bool PrayedThisWeek => prayedThisWeek;

        /// <summary>
        /// Sets the weekly limit from the host's own prayed_this_week flag before
        /// a round. The host's campaign flag is the source of truth; this model
        /// only mirrors it for the round it decides.
        /// </summary>
        internal void SetPrayedThisWeek(bool spent)
        {
            prayedThisWeek = spent;
        }

        /// <summary>
        /// Clears the weekly limit. The native flag is set back to 0 by the
        /// bishop's weekly event (npc_bishop.dat, on_came_to_finish). This model
        /// does not choose when that event happens.
        /// </summary>
        internal void ResetForBishopWeek()
        {
            prayedThisWeek = false;
        }

        /// <summary>
        /// Arbitrates the starts that reached the host in one round, in arrival
        /// order. A start that is refused is reported and changes no state.
        /// </summary>
        internal SermonStartRound Arbitrate(IList<SermonStartCandidate> starts)
        {
            int count = starts == null ? 0 : starts.Count;
            var round = new SermonStartRound
            {
                Revision = revision,
                Decisions = new SermonStartDecision[count],
            };
            var contenders = new List<Contender>();
            var actorsInRound = new HashSet<ulong>();
            var operationsInRound = new HashSet<ulong>();

            for (int i = 0; i < count; i++)
            {
                var start = starts[i];
                var decision = new SermonStartDecision { Refusal = SermonStartRefusal.InvalidInput };
                round.Decisions[i] = decision;
                if (start == null) continue;
                decision.ActorSteamId = start.ActorSteamId;
                decision.OperationId = start.OperationId;

                if (start.ActorSteamId == 0UL || !start.ActorAdmitted)
                {
                    decision.Refusal = SermonStartRefusal.NotAdmitted;
                    continue;
                }
                if (start.SessionEpoch != sessionEpoch)
                {
                    decision.Refusal = SermonStartRefusal.WrongSession;
                    continue;
                }
                if (start.OperationId == 0UL || string.IsNullOrEmpty(start.PrayerCraftId) ||
                    !Finite(start.ChurchQuality) || !Finite(start.PrayerNeedsQuality) ||
                    start.PrayerNeedsQuality < 0f)
                {
                    decision.Refusal = SermonStartRefusal.InvalidInput;
                    continue;
                }
                if (prayedThisWeek)
                {
                    decision.Refusal = SermonStartRefusal.WeeklyLimit;
                    continue;
                }
                // One start per player and per operation ID in a round, and no
                // operation ID that already won or lost in an earlier round.
                if (seenOperations.Contains(start.OperationId) || operationsInRound.Contains(start.OperationId) ||
                    actorsInRound.Contains(start.ActorSteamId))
                {
                    decision.Refusal = SermonStartRefusal.DuplicateOperation;
                    continue;
                }
                byte[] rank;
                if (!HostCommandTieBreak.TryRank(
                        sessionEpoch, church, revision, start.ActorSteamId, out rank))
                {
                    decision.Refusal = SermonStartRefusal.InvalidInput;
                    continue;
                }
                operationsInRound.Add(start.OperationId);
                actorsInRound.Add(start.ActorSteamId);
                contenders.Add(new Contender { Index = i, Start = start, Rank = rank });
            }

            if (contenders.Count == 0) return round;

            contenders.Sort((left, right) => HostCommandTieBreak.Compare(
                left.Rank, left.Start.ActorSteamId, left.Start.OperationId,
                right.Rank, right.Start.ActorSteamId, right.Start.OperationId));

            foreach (var contender in contenders)
                seenOperations.Add(contender.Start.OperationId);

            for (int i = 1; i < contenders.Count; i++)
                round.Decisions[contenders[i].Index].Refusal = SermonStartRefusal.LostToEarlierStart;

            var winner = contenders[0];
            round.Decisions[winner.Index].Won = true;
            round.Decisions[winner.Index].Refusal = SermonStartRefusal.None;
            round.HasWinner = true;
            round.WinnerActorSteamId = winner.Start.ActorSteamId;
            round.WinnerOperationId = winner.Start.OperationId;
            round.FrozenChurchQuality = winner.Start.ChurchQuality;
            round.FrozenPrayerCraftId = winner.Start.PrayerCraftId;
            round.FrozenPrayerNeedsQuality = winner.Start.PrayerNeedsQuality;
            round.SuccessPercent = SuccessPercent(winner.Start.ChurchQuality, winner.Start.PrayerNeedsQuality);
            round.Success = Roll(round.Revision, winner.Start.ActorSteamId, winner.Start.OperationId, round.SuccessPercent);

            prayedThisWeek = true;
            revision = revision == ulong.MaxValue ? 1UL : revision + 1UL;
            return round;
        }

        /// <summary>
        /// The native success chance (PrayLogics.CalculatePray). A prayer with no
        /// requirement always succeeds. Otherwise the percent is the rounded
        /// quality over the need, clamped to 0 through 100.
        /// </summary>
        internal static int SuccessPercent(float churchQuality, float needsQuality)
        {
            if (Math.Abs(needsQuality) < 0.00001f) return 100;
            double percent = Math.Round((double)(churchQuality / needsQuality * 100f));
            if (percent > 100d) return 100;
            if (percent < 0d) return 0;
            return (int)percent;
        }

        private bool Roll(ulong roundRevision, ulong actorSteamId, ulong operationId, int percent)
        {
            if (percent >= 100) return true;
            var material = new byte[8 + HostCommandResourceKey.CanonicalBytes + 8 + 8 + 8];
            int offset = 0;
            HostCommandResources.WriteUInt64(material, offset, sessionEpoch);
            offset += 8;
            church.CopyCanonicalTo(material, offset);
            offset += HostCommandResourceKey.CanonicalBytes;
            HostCommandResources.WriteUInt64(material, offset, roundRevision);
            offset += 8;
            HostCommandResources.WriteUInt64(material, offset, actorSteamId);
            offset += 8;
            HostCommandResources.WriteUInt64(material, offset, operationId);
            byte[] digest = HostCommandResources.Digest(RollDomain, material);
            uint value = BitConverter.ToUInt32(digest, 0);
            return value % 100u < (uint)percent;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private sealed class Contender
        {
            internal int Index;
            internal SermonStartCandidate Start;
            internal byte[] Rank;
        }
    }
}
