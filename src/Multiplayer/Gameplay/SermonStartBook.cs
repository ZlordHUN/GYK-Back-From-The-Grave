using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's book for sermon.start:v1 (decision 78). The host decides only
    /// who may preach. One winner per church and per bishop week, and a winning
    /// start holds its church for a bounded time, so a losing press gets "under
    /// way" while it lasts. The week's flag is the host's own prayed_this_week,
    /// passed in by the caller on each decision. The success roll is not made
    /// here: the winner's own game rolls natively.
    ///
    /// A winner can give its start back with an abandon, but only while its hold
    /// is open, the abandon comes from the same actor and operation, and the
    /// winner has not reported that its sermon ran. A winner that reported its
    /// run keeps the week spent.
    /// </summary>
    internal sealed class SermonStartBook
    {
        /// <summary>How long a winning start holds its church, in host seconds.</summary>
        public const float UnderWaySeconds = 20f;

        /// <summary>The most answers the book keeps for resends. The oldest is dropped first.</summary>
        public const int MaximumAnswers = 256;

        private readonly ulong sessionEpoch;
        private readonly Dictionary<HostCommandResourceKey, Church> churches =
            new Dictionary<HostCommandResourceKey, Church>();
        private readonly Dictionary<ulong, Answer> answers = new Dictionary<ulong, Answer>();
        private ulong nextSequence = 1UL;

        internal SermonStartBook(ulong sessionEpoch)
        {
            if (sessionEpoch == 0UL) throw new ArgumentOutOfRangeException(nameof(sessionEpoch));
            this.sessionEpoch = sessionEpoch;
        }

        internal ulong SessionEpoch => sessionEpoch;

        /// <summary>How many answers the book keeps for resends. It never exceeds <see cref="MaximumAnswers"/>.</summary>
        internal int AnswerCount => answers.Count;

        /// <summary>
        /// True when this start would win now: no sermon under way in the
        /// church, the week is not spent, and the operation is new. Changes nothing.
        /// </summary>
        internal bool WouldAccept(ulong actorSteamId, ulong epoch, ulong operationId,
            HostCommandResourceKey church, bool weekSpent, float nowSeconds)
        {
            if (epoch != sessionEpoch || actorSteamId == 0UL || operationId == 0UL || !church.IsValid ||
                answers.ContainsKey(operationId) || weekSpent)
                return false;
            if (ChurchFor(church).UnderWayAt(nowSeconds))
                return false;
            return true;
        }

        /// <summary>
        /// Decides one press and records its answer, once. A resend of an
        /// operation gets the answer it was given, and nothing changes. The
        /// caller must check <see cref="WouldAccept"/> first and set the host's
        /// flag and advance the campaign head before a win is recorded here.
        /// </summary>
        internal byte Decide(ulong actorSteamId, ulong epoch, ulong operationId, HostCommandResourceKey church,
            string prayerCraftId, bool weekSpent, float nowSeconds, out bool accepted)
        {
            accepted = false;
            if (answers.TryGetValue(operationId, out Answer known))
            {
                // The same operation is answered once. A resend returns the recorded
                // answer and is never a new win. A different actor under the same ID is refused.
                return known.ActorSteamId == actorSteamId ? known.Code : SermonStartWire.RefusedCode;
            }

            if (epoch != sessionEpoch || actorSteamId == 0UL || operationId == 0UL || !church.IsValid)
                return SermonStartWire.RefusedCode;

            Church state = ChurchFor(church);
            byte code;
            if (state.UnderWayAt(nowSeconds))
            {
                code = SermonStartWire.UnderWayCode;
            }
            else if (weekSpent)
            {
                code = SermonStartWire.WeekSpentCode;
            }
            else
            {
                if (state.Arbiter == null &&
                    !SermonStartArbiter.TryCreate(sessionEpoch, church, out state.Arbiter))
                    return SermonStartWire.RefusedCode;
                // The host's flag is the weekly source of truth. It is clear here,
                // because a spent week returned above.
                state.Arbiter.SetPrayedThisWeek(weekSpent);
                var candidate = new SermonStartCandidate
                {
                    ActorSteamId = actorSteamId,
                    ActorAdmitted = true,
                    SessionEpoch = epoch,
                    OperationId = operationId,
                    ChurchQuality = 0f,
                    PrayerCraftId = prayerCraftId,
                    PrayerNeedsQuality = 0f,
                };
                SermonStartRound round = state.Arbiter.Arbitrate(new[] { candidate });
                if (round.HasWinner && round.WinnerOperationId == operationId)
                {
                    state.HoldFor(actorSteamId, operationId, nowSeconds);
                    code = SermonStartWire.AcceptedCode;
                    accepted = true;
                }
                else
                {
                    code = SermonStartWire.RefusedCode;
                }
            }

            Remember(operationId, new Answer { ActorSteamId = actorSteamId, Code = code });
            return code;
        }

        /// <summary>
        /// True when an abandon would give the start back now: the actor holds the
        /// church for this operation, the hold is still open, and the actor has not
        /// reported that its sermon ran. Changes nothing.
        /// </summary>
        internal bool WouldRestore(ulong actorSteamId, ulong epoch, ulong operationId,
            HostCommandResourceKey church, float nowSeconds)
        {
            if (epoch != sessionEpoch || actorSteamId == 0UL || operationId == 0UL || !church.IsValid)
                return false;
            Church state = ChurchFor(church);
            return state.HoldMatches(actorSteamId, operationId, nowSeconds) && !state.HoldRan;
        }

        /// <summary>
        /// Gives the start back: releases the church hold and turns the start's
        /// recorded accept into a refusal, so a later resend of that start cannot
        /// run a sermon. Returns false, with nothing changed, unless
        /// <see cref="WouldRestore"/> holds.
        /// </summary>
        internal bool Restore(ulong actorSteamId, ulong epoch, ulong operationId,
            HostCommandResourceKey church, float nowSeconds)
        {
            if (!WouldRestore(actorSteamId, epoch, operationId, church, nowSeconds))
                return false;
            ChurchFor(church).ReleaseHold();
            if (answers.TryGetValue(operationId, out Answer start) && start.Code == SermonStartWire.AcceptedCode)
            {
                start.Code = SermonStartWire.RefusedCode;
                answers[operationId] = start;
            }

            return true;
        }

        /// <summary>
        /// Records that the winner's replay ran its sermon. From then on the start
        /// cannot be given back. False, with nothing changed, unless the actor holds
        /// the church for this operation and the hold is still open.
        /// </summary>
        internal bool MarkRan(ulong actorSteamId, ulong epoch, ulong operationId,
            HostCommandResourceKey church, float nowSeconds)
        {
            if (epoch != sessionEpoch || actorSteamId == 0UL || operationId == 0UL || !church.IsValid)
                return false;
            Church state = ChurchFor(church);
            if (!state.HoldMatches(actorSteamId, operationId, nowSeconds) || state.HoldRan)
                return false;
            state.HoldRan = true;
            return true;
        }

        /// <summary>
        /// Releases a departed starter. Its hold on a church ends, and the answers
        /// it was given are dropped. The week stays spent, because the host's flag
        /// is campaign state and the accepted start already set it.
        /// </summary>
        internal int ReleaseActor(ulong steamId)
        {
            if (steamId == 0UL) return 0;
            int released = 0;
            foreach (Church church in churches.Values)
            {
                if (church.HoldActor == steamId && church.HoldOpen)
                {
                    church.ReleaseHold();
                    released++;
                }
            }

            var departed = new List<ulong>();
            foreach (KeyValuePair<ulong, Answer> answer in answers)
            {
                if (answer.Value.ActorSteamId == steamId)
                    departed.Add(answer.Key);
            }

            foreach (ulong operationId in departed)
                answers.Remove(operationId);
            return released;
        }

        private Church ChurchFor(HostCommandResourceKey key)
        {
            if (!churches.TryGetValue(key, out Church state))
            {
                state = new Church();
                churches[key] = state;
            }

            return state;
        }

        private void Remember(ulong operationId, Answer answer)
        {
            // The oldest answer is dropped first, so the book stays bounded.
            if (!answers.ContainsKey(operationId) && answers.Count >= MaximumAnswers)
            {
                ulong oldest = 0UL;
                ulong oldestSequence = ulong.MaxValue;
                foreach (KeyValuePair<ulong, Answer> kept in answers)
                {
                    if (kept.Value.Sequence < oldestSequence)
                    {
                        oldestSequence = kept.Value.Sequence;
                        oldest = kept.Key;
                    }
                }

                answers.Remove(oldest);
            }

            answer.Sequence = nextSequence;
            nextSequence = nextSequence == ulong.MaxValue ? 1UL : nextSequence + 1UL;
            answers[operationId] = answer;
        }

        private struct Answer
        {
            public ulong ActorSteamId;
            public byte Code;
            public ulong Sequence;
        }

        private sealed class Church
        {
            internal SermonStartArbiter Arbiter;
            internal bool HoldOpen;
            internal bool HoldRan;
            internal ulong HoldActor;
            private ulong holdOperation;
            private float holdUntil;

            internal bool UnderWayAt(float nowSeconds)
            {
                if (HoldOpen && nowSeconds >= holdUntil)
                    ReleaseHold();
                return HoldOpen;
            }

            internal bool HoldMatches(ulong actorSteamId, ulong operationId, float nowSeconds)
            {
                return UnderWayAt(nowSeconds) && HoldActor == actorSteamId && holdOperation == operationId;
            }

            internal void HoldFor(ulong actorSteamId, ulong operationId, float nowSeconds)
            {
                HoldOpen = true;
                HoldRan = false;
                HoldActor = actorSteamId;
                holdOperation = operationId;
                holdUntil = nowSeconds + UnderWaySeconds;
            }

            internal void ReleaseHold()
            {
                HoldOpen = false;
                HoldRan = false;
                HoldActor = 0UL;
                holdOperation = 0UL;
                holdUntil = 0f;
            }
        }
    }
}
