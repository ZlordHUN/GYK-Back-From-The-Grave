using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using Newtonsoft.Json.Linq;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What a held party frame asks the host to decide.</summary>
    internal enum HeldTradeFrameKind : byte
    {
        /// <summary>A readiness request. Can complete both ready and freeze a commit.</summary>
        Ready = 1,

        /// <summary>A party's cancellation of a trade that has no frozen commit. Refunds the escrow.</summary>
        Cancel = 2
    }

    /// <summary>
    /// One admitted party frame the host has not decided yet (Phase A SAVECUT). The sender is the authenticated
    /// Steam id it arrived from; the session token is held by the queue entry, not here.
    /// </summary>
    internal sealed class HeldTradeFrame
    {
        internal HeldTradeFrame(HeldTradeFrameKind kind, ulong sender, ulong sessionId, int sequence,
            int ownRevision, int partnerRevision, bool ready, string reason)
        {
            Kind = kind;
            Sender = sender;
            SessionId = sessionId;
            Sequence = sequence;
            OwnRevision = ownRevision;
            PartnerRevision = partnerRevision;
            Ready = ready;
            Reason = reason;
        }

        internal HeldTradeFrameKind Kind { get; }
        internal ulong Sender { get; }
        internal ulong SessionId { get; }
        internal int Sequence { get; }
        internal int OwnRevision { get; }
        internal int PartnerRevision { get; }
        internal bool Ready { get; }
        internal string Reason { get; }
    }

    /// <summary>
    /// The trade lane of the item hold (Phase A SAVECUT). While the host's record round holds items, the host does
    /// not decide a readiness request or an uncommitted cancellation: the frame waits in <see cref="heldTradeFrames"/>
    /// and is replayed after the hold, through the same handler, after the token, lobby-membership and handler checks.
    /// Offers, acknowledgements, replays of a decision already made, the commit resend and the trade's own start are
    /// reports or replays and are never held. The host's own trade edits are refused while a frame waits or the hold
    /// is on. Heuristic windows (no acknowledgement exists on the wire) guard the ask preparation; see
    /// <see cref="PrepareTradeAsk"/>.
    /// </summary>
    public sealed partial class PlayerTradeManager
    {
        // Heuristic bounds. Each one is measured from a host send, and each is a bound on a party-side effect that the
        // host cannot observe, not an acknowledgement of it.

        /// <summary>The resend interval of a frozen commit in <c>TickHostTrades</c>, used as a margin on each window.</summary>
        private const float TradeHoldResendMarginSeconds = 2f;

        /// <summary>
        /// A frozen commit with no <c>CommitAck</c>. The party applies a commit at once, or retries a failed grant for
        /// up to <see cref="PlayerTradeRetryPolicy.DeliveryHorizonSeconds"/>. After that the host stops resending. A
        /// commit that is still in transit can grant items after the member was captured.
        /// </summary>
        internal const float CommitInTransitSeconds =
            PlayerTradeRetryPolicy.DeliveryHorizonSeconds + TradeHoldResendMarginSeconds;

        /// <summary>
        /// A host cancellation delivered to a party that still holds escrow. The party refunds on receipt and may retry
        /// the refund for the full horizon. A party that keeps its escrow (<see cref="PlayerTradeUnknownOutcome.KeepAfterSeconds"/>)
        /// ignores a later cancel (<c>ReceiveCancel</c>, the kept branch), but a keep whose own return is still being
        /// retried finishes after that. Measured from the host's send, so it covers a request sent earlier.
        /// </summary>
        internal const float TerminalCancelInTransitSeconds =
            PlayerTradeUnknownOutcome.KeepAfterSeconds + PlayerTradeRetryPolicy.DeliveryHorizonSeconds +
            TradeHoldResendMarginSeconds;

        /// <summary>The lane name the ask preparation registers under (see <see cref="SaveCutItemHold"/>).</summary>
        internal const string TradeAskLane = "trade.commit";

        private readonly SaveCutHeldQueue<HeldTradeFrame> heldTradeFrames = new SaveCutHeldQueue<HeldTradeFrame>();
        private readonly Dictionary<ulong, CommitInTransit> commitInTransit = new Dictionary<ulong, CommitInTransit>();
        // One window per member. Each member's window closes on that member's own CancelSettled, or on the fallback.
        private readonly Dictionary<ulong, TerminalCancelInTransit> terminalCancelInTransit =
            new Dictionary<ulong, TerminalCancelInTransit>();
        private SaveCutAskRegistration tradeAskRegistration;
        private int tradeFramesHeld;
        private int tradeFramesReplayed;
        private int tradeFramesDropped;
        private int tradeFramesRefused;

        private sealed class CommitInTransit
        {
            internal CommitInTransit(ulong sessionId, float until, List<ExpectedLanding> expected)
            {
                SessionId = sessionId;
                Until = until;
                Expected = expected;
            }

            internal ulong SessionId { get; }
            internal float Until { get; }

            /// <summary>
            /// The items this commit is delivering to the member that have not been seen on the ground yet. An item
            /// that does not fit the member's inventory is dropped at its feet; the member's drop create is the one
            /// way the host hears of it, so each entry is matched once against such a create.
            /// </summary>
            internal List<ExpectedLanding> Expected { get; }
        }

        /// <summary>One delivered item as it would lie on the ground: its id (or the replacement id the game makes), and its count.</summary>
        private sealed class ExpectedLanding
        {
            internal ExpectedLanding(string id, string replacementId, int value)
            {
                Id = id;
                ReplacementId = replacementId;
                Value = value;
            }

            internal string Id { get; }
            internal string ReplacementId { get; }
            internal int Value { get; }
        }

        /// <summary>True while an admitted frame must wait: the item hold is on, or an earlier frame waits.</summary>
        private bool TradeFramesWaitNow => SaveCutItemHold.IsHolding || heldTradeFrames.HasPending;

        /// <summary>
        /// Refuses a host-local trade edit (an offer press, a ready press, a reset or a close) while the hold is on or a
        /// frame waits, with a notice. The hold is bound only on the host, so a joiner never reads it on.
        /// </summary>
        private bool RefuseTradeEditWhileHeld()
        {
            if (!TradeFramesWaitNow)
                return false;
            ReportTradeNotice("The game is saving your items; the trade cannot change for a moment.",
                "Trade paused", true);
            return true;
        }

        /// <summary>
        /// True while any of this player's trade items is held in memory and not yet placed: a parked refund or
        /// delivery, a late delivery that is still retrying or parked (lateDeliveries), or an escrow quarantined
        /// after its outcome could not be settled. Each held state counts only while the trade session it was held
        /// in is still the current one: the hold ends with that session. The items themselves are not touched.
        /// One predicate serves every route that refuses the local player's save ask.
        /// </summary>
        private bool LocalTradeItemsHeld =>
            (localHeldRefund?.Parked == true && IsHeldInCurrentSession(localHeldRefund.Binding)) ||
            (localHeldDelivery?.Parked == true && IsHeldInCurrentSession(localHeldDelivery.Committed.Binding)) ||
            lateDeliveries.Exists(held => IsHeldInCurrentSession(held.Committed.Binding)) ||
            (localEscrowQuarantined && IsHeldInCurrentSession(localQuarantineBinding));

        private bool IsHeldInCurrentSession(Operations.ActorOperationSessionBinding heldIn) =>
            heldIn != null && IsCurrentTradeSession(heldIn);

        private static ulong LocalSteamId() => SteamManager.Initialized ? SteamUser.GetSteamID().m_SteamID : 0UL;

        /// <summary>
        /// The member side of the trade lane's ask preparation. The registry runs on the host, but a member produces its
        /// own body for a save round, so it asks the same trade preparation for itself before it produces one. Passes
        /// when no trade manager is installed.
        /// </summary>
        internal static bool TryPrepareLocalSaveAsk(out string refusal)
        {
            refusal = null;
            PlayerTradeManager manager = instance;
            return manager == null || manager.PrepareTradeAsk(LocalSteamId(), out refusal, out SaveAskBlock _);
        }

        private void RegisterTradeAskPreparer()
        {
            if (tradeAskRegistration == null)
                tradeAskRegistration = SaveCutItemHold.RegisterAskPreparer(TradeAskLane, PrepareTradeAsk);
        }

        private void UnregisterTradeAskPreparer()
        {
            if (tradeAskRegistration == null)
                return;
            SaveCutItemHold.UnregisterAskPreparer(TradeAskLane, tradeAskRegistration);
            tradeAskRegistration = null;
        }

        /// <summary>
        /// The trade lane's ask preparation. It only reads state and refuses, so it has nothing to undo, and it sends
        /// nothing: the commit resend of <c>TickHostTrades</c> keeps running during the hold, and a refused member is
        /// asked again by a later round. Refuses a member who (a) is a party of a begun trade, whose escrow may be open
        /// and may be moving in transit; (b) has a frozen commit with no <c>CommitAck</c> inside its window; (c) was a
        /// party of a begun trade that the host cancelled inside its window. Only (a) is host-visible. (b) and (c) are
        /// heuristic bounds that stand in for an acknowledgement the wire does not carry. A refusal says what it
        /// found: <see cref="SaveAskBlock.TradeOpen"/> for (a), <see cref="SaveAskBlock.TradeInTransit"/> for (b) and (c)
        /// (the trade has ended, but its commit or cancellation is still on the way) and
        /// <see cref="SaveAskBlock.TradeItemsHeld"/> for (d) (the player's own trade items held in memory, which can last
        /// until the session ends), so the cancelled save can word each truly.
        /// </summary>
        private bool PrepareTradeAsk(ulong memberSteamId, out string refusal, out SaveAskBlock block)
        {
            refusal = null;
            block = SaveAskBlock.None;
            // (d) is this player's own trade items still held in memory: a refund or delivery parked after its bounded
            // retry gave up (GiveUpLocalRetry), a late delivery still retrying or parked, or an escrow quarantined
            // because a commit's campaign head changed. The items are still owed to
            // the owner, so the player gives no body until they settle or the player leaves.
            // Only the local player is refused: a held item never blocks another member's save.
            if (memberSteamId != 0UL && memberSteamId == LocalSteamId() && LocalTradeItemsHeld)
            {
                refusal = "trade items are still held in memory";
                block = SaveAskBlock.TradeItemsHeld;
                return false;
            }
            foreach (HostTrade trade in hostTrades.Values)
            {
                if (!trade.Begun)
                    continue;
                if (trade.Inviter.m_SteamID == memberSteamId || trade.Invitee.m_SteamID == memberSteamId)
                {
                    refusal = "a trade is open";
                    block = SaveAskBlock.TradeOpen;
                    return false;
                }
            }
            float now = Time.realtimeSinceStartup;
            if (commitInTransit.TryGetValue(memberSteamId, out CommitInTransit commit) && now < commit.Until)
            {
                refusal = "a trade commit is in transit";
                block = SaveAskBlock.TradeInTransit;
                return false;
            }
            if (terminalCancelInTransit.TryGetValue(memberSteamId, out TerminalCancelInTransit cancelled) &&
                now < cancelled.Until)
            {
                refusal = "a trade cancellation is in transit";
                block = SaveAskBlock.TradeInTransit;
                return false;
            }
            return true;
        }

        /// <summary>
        /// A commit was sent to this member: its window runs from this send (a resend renews it, and keeps what an
        /// earlier send of the same commit already matched). <paramref name="incoming"/> is what the commit delivers.
        /// </summary>
        private void NoteCommitInTransit(ulong member, ulong sessionId, IList<string> incoming)
        {
            List<ExpectedLanding> expected =
                commitInTransit.TryGetValue(member, out CommitInTransit earlier) && earlier.SessionId == sessionId
                    ? earlier.Expected
                    : ReadExpectedLandings(incoming);
            commitInTransit[member] = new CommitInTransit(
                sessionId, Time.realtimeSinceStartup + CommitInTransitSeconds, expected);
        }

        // What each delivered item would be called and counted on the ground. A document the host cannot read gives no
        // entry, so that item is never reserved: an overflow is then an ordinary drop (the failure is never a loss).
        private static List<ExpectedLanding> ReadExpectedLandings(IList<string> incoming)
        {
            var expected = new List<ExpectedLanding>();
            if (incoming == null) return expected;
            for (int i = 0; i < incoming.Count && expected.Count < MaximumExpectedLandings; i++)
            {
                try
                {
                    JObject document = JObject.Parse(incoming[i]);
                    string id = (string)document["id"];
                    int? value = (int?)document["value"];
                    if (string.IsNullOrEmpty(id) || value == null || value.Value <= 0) continue;
                    // The game swaps an item for its replacement on a drop when the player has the definition's flag
                    // (the three dark-curse organs); the receiver's own flag decides, so either id may land.
                    string replacement = null;
                    var replace = GameBalance.me?.GetDataOrNull<ItemDefinition>(id)?.item_replace;
                    if (replace != null && !string.IsNullOrEmpty(replace.replace_id) &&
                        !string.IsNullOrEmpty(replace.player_flag))
                        replacement = replace.replace_id;
                    expected.Add(new ExpectedLanding(id, replacement, value.Value));
                }
                catch (Exception)
                {
                    // Not read: nothing is expected for this document.
                }
            }
            return expected;
        }

        /// <summary>A commit holds at most six items per party (the offer's own bound).</summary>
        private const int MaximumExpectedLandings = 6;

        /// <summary>
        /// Host only. True when <paramref name="itemId"/> counted <paramref name="value"/> that <paramref name="creator"/>
        /// just dropped is one of the items a committed trade is still delivering to it. It answers once for each
        /// delivered item and only inside the commit's window, which ends with the member's acknowledgement, its
        /// departure or the delivery horizon. The drop claim book reserves a drop this answers for to its creator.
        /// </summary>
        internal bool TryMatchOverflowLanding(ulong creator, string itemId, int value)
        {
            if (!IsHost || creator == 0UL || string.IsNullOrEmpty(itemId) || value <= 0)
                return false;
            if (!commitInTransit.TryGetValue(creator, out CommitInTransit window) ||
                Time.realtimeSinceStartup >= window.Until)
                return false;
            for (int i = 0; i < window.Expected.Count; i++)
            {
                ExpectedLanding landing = window.Expected[i];
                if (landing.Value != value ||
                    (!string.Equals(landing.Id, itemId, StringComparison.Ordinal) &&
                     !string.Equals(landing.ReplacementId, itemId, StringComparison.Ordinal)))
                    continue;
                window.Expected.RemoveAt(i);
                return true;
            }
            return false;
        }

        private static bool MatchOverflowLanding(ulong creator, string itemId, int value) =>
            instance != null && instance.TryMatchOverflowLanding(creator, itemId, value);

        /// <summary>The claim book asks this manager which drops are a trade's overflow (see CombatSync.BindTradeOverflowMatcher).</summary>
        private static void BindTradeOverflowMatcher() =>
            CombatSync.BindTradeOverflowMatcher(MatchOverflowLanding);

        /// <summary>The member acknowledged this session's commit: its window closes.</summary>
        private void ClearCommitInTransit(ulong member, ulong sessionId)
        {
            if (commitInTransit.TryGetValue(member, out CommitInTransit pending) && pending.SessionId == sessionId)
                commitInTransit.Remove(member);
        }

        /// <summary>
        /// A member's window after a host cancellation of a begun trade: the trade's session and binding, and the fallback
        /// end. It is cleared early only by that member's CancelSettled for the same session (WP-14).
        /// </summary>
        private sealed class TerminalCancelInTransit
        {
            internal TerminalCancelInTransit(ulong sessionId, ActorOperationSessionBinding binding, float until)
            {
                SessionId = sessionId;
                Binding = binding;
                Until = until;
            }

            internal ulong SessionId { get; }
            internal ActorOperationSessionBinding Binding { get; }
            internal float Until { get; }
        }

        private void NoteTerminalCancelInTransit(ulong member, ulong sessionId, ActorOperationSessionBinding binding)
        {
            terminalCancelInTransit[member] = new TerminalCancelInTransit(
                sessionId, binding, Time.realtimeSinceStartup + TerminalCancelInTransitSeconds);
        }

        /// <summary>
        /// The member's CancelSettled for a host cancellation. It closes that member's window only when the member is the
        /// sender (the key), the trade session is the one the window was opened for, and the binding is the same session.
        /// Another member's, an unknown session, a stale session and a replay leave the window as it is.
        /// </summary>
        private void ClearTerminalCancelInTransit(ulong member, ulong sessionId, ActorOperationSessionBinding binding)
        {
            if (terminalCancelInTransit.TryGetValue(member, out TerminalCancelInTransit window) &&
                window.SessionId == sessionId && SameTradeSession(window.Binding, binding))
                terminalCancelInTransit.Remove(member);
        }

        /// <summary>A peer left: its windows and its held frames go with it, with no frame sent (Phase A SAVECUT).</summary>
        internal void TradeHoldReleasedFor(ulong peer)
        {
            commitInTransit.Remove(peer);
            terminalCancelInTransit.Remove(peer);
        }

        private void ForgetTradeFramesOf(ulong peer)
        {
            SaveCutHeldEntry<HeldTradeFrame>[] forgotten = heldTradeFrames.ForgetSender(peer);
            tradeFramesDropped += forgotten.Length;
            if (forgotten.Length != 0)
                LogTradeHoldTally("a peer's release");
        }

        /// <summary>The session ended: the held frames are dropped, since the trades they name are cancelled by Shutdown.</summary>
        private void DropTradeFramesAtSessionEnd()
        {
            SaveCutHeldEntry<HeldTradeFrame>[] dropped = heldTradeFrames.Clear();
            tradeFramesDropped += dropped.Length;
            if (dropped.Length != 0)
                LogTradeHoldTally("the session's end");
        }

        /// <summary>
        /// Holds one admitted frame that must wait. Returns true when the frame is answered here, whether it was queued
        /// or refused. A full queue refuses a readiness request with the state the host already has, and drops a
        /// cancellation, which the party re-asks for and keeps past its own wait.
        /// </summary>
        private bool TryHoldHostTradeFrame(HeldTradeFrame frame, HostTrade trade)
        {
            if (heldTradeFrames.TryEnqueue(frame.Sender, hostTradeHistoryBinding, frame, out SaveCutHeldRefusal refusal))
            {
                tradeFramesHeld++;
                LogTradeHoldTally("a held frame");
                return true;
            }
            tradeFramesRefused++;
            LogTradeHoldTally("a refused frame (" + refusal + ")");
            if (frame.Kind == HeldTradeFrameKind.Ready && trade != null)
                DeliverReadiness(trade);
            return true;
        }

        /// <summary>
        /// Replays what waits, once the hold is off, oldest first. An entry whose binding is no longer the current host
        /// binding is dropped, never applied.
        /// </summary>
        private void DrainHeldTradeFrames()
        {
            if (!heldTradeFrames.HasPending || SaveCutItemHold.IsHolding)
                return;
            heldTradeFrames.Drain(
                entry => ReplayHeldTradeFrame(entry.Item),
                hostTradeHistoryBinding,
                entry => tradeFramesDropped++,
                (entry, fault) => HandBackHeldTradeFrame(entry.Item),
                () => SaveCutItemHold.IsHolding);
            LogTradeHoldTally("the replay");
        }

        private void ReplayHeldTradeFrame(HeldTradeFrame frame)
        {
            CSteamID sender = new CSteamID(frame.Sender);
            // A sender who has left gets no decision. The handler re-checks the party, the session and the trade.
            if (!IsCurrentLobbyMember(sender))
            {
                tradeFramesDropped++;
                return;
            }
            tradeFramesReplayed++;
            if (frame.Kind == HeldTradeFrameKind.Ready)
                HostHandleReady(sender, frame.SessionId, frame.Sequence, frame.OwnRevision,
                    frame.PartnerRevision, frame.Ready, replay: true);
            else
                HostHandleCancel(sender, frame.SessionId, frame.Reason, replay: true);
        }

        /// <summary>A replayed frame faulted: a readiness request gets the state the host already has, and nothing is decided.</summary>
        private void HandBackHeldTradeFrame(HeldTradeFrame frame)
        {
            if (frame.Kind == HeldTradeFrameKind.Ready &&
                hostTrades.TryGetValue(frame.SessionId, out HostTrade trade) && IsCurrentHostTrade(trade))
                DeliverReadiness(trade);
        }

        private void LogTradeHoldTally(string where)
        {
            CoopMod.Logger.LogInfo("[SaveCut] Phase A SAVECUT trade: " + tradeFramesHeld + " held, " +
                tradeFramesReplayed + " replayed, " + tradeFramesDropped + " dropped, " + tradeFramesRefused +
                " refused (" + where + ").");
        }
    }
}
