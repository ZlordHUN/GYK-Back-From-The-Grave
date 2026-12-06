using System;
using System.Collections.Generic;
using System.Globalization;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The door a frame of the multiplayer save lane goes through on the host before the host runtime sees it
    /// (Phase A slice NP3). It finds the runtime of the running session; it builds one when an admitted member's
    /// first save request arrives before the host has saved even once (a request is the only frame that may,
    /// and only from a lobby member the host admitted, never from the host itself, never from another session,
    /// and at most once in <see cref="BindingRetryMilliseconds"/> however many requests come); and what it has to
    /// drop or what fails inside it is written through the lane's bounded log (a line per sender and interval),
    /// never a line a frame. It reads nothing of the game: the production binding gives it the runtime, the way
    /// to build one and a clock, and a test gives it doubles.
    /// </summary>
    internal sealed class MultiplayerSaveHostIngress
    {
        /// <summary>The least time between two attempts to build the binding for a save request.</summary>
        internal const long BindingRetryMilliseconds = 5000L;

        /// <summary>The runtime of the running session, or null when there is none.</summary>
        internal delegate MultiplayerSaveHostRuntime RuntimeSource();

        /// <summary>
        /// Builds the binding, and so the runtime, of the running session. False, with the reason, when it
        /// cannot be built (this game was not opened from a campaign checkpoint save).
        /// </summary>
        internal delegate bool RuntimeBuilder(out MultiplayerSaveHostRuntime runtime, out string refusal);

        /// <summary>The least time between two refusal answers to one member.</summary>
        internal const long RefusalReplyIntervalMilliseconds = 2000L;

        private const int MaximumReplySenders = 64;

        private readonly Func<long> nowMilliseconds;
        private readonly Func<ulong, byte[], bool> sendToMember;
        private readonly Dictionary<ulong, long> repliedAt = new Dictionary<ulong, long>();
        private readonly MultiplayerSaveRefusalLog dropped;
        private readonly MultiplayerSaveRefusalLog faults;
        private long nextAttemptAt;
        private bool attempted;
        private int attempts;

        internal MultiplayerSaveHostIngress(Func<long> clock, MultiplayerSaveRefusalLog droppedLog,
            MultiplayerSaveRefusalLog faultLog, Func<ulong, byte[], bool> sendRefusalToMember = null)
        {
            if (clock == null) throw new ArgumentNullException(nameof(clock));
            if (droppedLog == null) throw new ArgumentNullException(nameof(droppedLog));
            if (faultLog == null) throw new ArgumentNullException(nameof(faultLog));
            nowMilliseconds = clock;
            dropped = droppedLog;
            faults = faultLog;
            sendToMember = sendRefusalToMember;
        }

        /// <summary>How many times the door has tried to build the binding, for diagnostics and tests.</summary>
        internal int BindingAttempts => attempts;

        /// <summary>
        /// One frame of the lane from the authenticated sender. Nothing escapes: a frame that cannot be
        /// served is dropped with one bounded line, and a failure inside is caught and logged the same way.
        /// </summary>
        internal void Receive(ulong sender, byte[] data, int length, MultiplayerSaveReceiveContext context,
            RuntimeSource current, RuntimeBuilder build)
        {
            try
            {
                MultiplayerSaveHostRuntime runtime = current == null ? null : current();
                if (runtime == null) runtime = TryBuild(sender, data, length, context, build);
                if (runtime == null)
                {
                    dropped.Note(sender, "dropped a frame from " + sender.ToString(CultureInfo.InvariantCulture) +
                        ": this host has no multiplayer save runtime for the session");
                    // A member waits for an answer: it is told this host cannot serve the request.
                    Refuse(sender, data, length, context, HostCheckpointReason.NoCampaignHead);
                    return;
                }
                MultiplayerSaveReceiveVerdict verdict = runtime.Receive(sender, data, length, context);
                // A retired runtime and a member over its frame budget drop a request without a word.
                if (runtime.IsRetired && verdict == MultiplayerSaveReceiveVerdict.NoSession)
                    Refuse(sender, data, length, context, HostCheckpointReason.SessionMismatch);
                else if (verdict == MultiplayerSaveReceiveVerdict.OverBudget)
                    Refuse(sender, data, length, context, HostCheckpointReason.RateLimited);
            }
            catch (Exception ex)
            {
                faults.Note(sender, "a frame failed safely: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // Answers a dropped save request with a refusal, only when the sender is bound to this session as an
        // admitted member and the frame is a decodable save request of this session (never a stranger, the
        // host, another session or any other kind), and at most once per sender and interval; the sender table
        // is bounded. Nothing is said when the host has no way to send.
        private void Refuse(ulong sender, byte[] data, int length, MultiplayerSaveReceiveContext context,
            HostCheckpointReason reason)
        {
            if (sendToMember == null || !IsBoundMemberRequest(sender, data, length, context)) return;
            long now = nowMilliseconds();
            if (repliedAt.TryGetValue(sender, out long last) && now - last < RefusalReplyIntervalMilliseconds &&
                now >= last)
                return;
            if (!repliedAt.ContainsKey(sender) && repliedAt.Count >= MaximumReplySenders)
            {
                var stale = new List<ulong>();
                foreach (KeyValuePair<ulong, long> entry in repliedAt)
                    if (now < entry.Value || now - entry.Value >= RefusalReplyIntervalMilliseconds)
                        stale.Add(entry.Key);
                foreach (ulong id in stale) repliedAt.Remove(id);
                if (repliedAt.Count >= MaximumReplySenders) return;
            }
            // Decoded only after the reply limit, and only through the receive gate (slice NP4b).
            if (!MultiplayerSaveReceiveGate.TryReadDroppedSaveRequest(sender, data, length, context,
                    out MultiplayerSaveMessageCodec.Frame request))
                return;
            if (!MultiplayerSaveResult.TryRejected(reason, 0U, out MultiplayerSaveResult result) ||
                !MultiplayerSaveMessageCodec.Frame.TryCreateSaveResult(context.Session, request.RequestId, result,
                    out MultiplayerSaveMessageCodec.Frame answer) ||
                !MultiplayerSaveMessageCodec.TryEncode(answer, out byte[] bytes))
                return;
            repliedAt[sender] = now;
            sendToMember(sender, bytes);
        }

        private static bool IsBoundMemberRequest(ulong sender, byte[] data, int length,
            MultiplayerSaveReceiveContext context)
        {
            if (context == null || context.Session == null || !context.LocalIsHost) return false;
            if (sender == 0UL || sender == context.LocalActorSteamId || sender == context.Session.HostSteamId)
                return false;
            if (!MultiplayerSaveReceiveGate.TryPeekKind(data, length, out MultiplayerSaveMessageKind kind,
                    out MultiplayerSaveSession named) ||
                kind != MultiplayerSaveMessageKind.SaveRequest || !context.Session.Equals(named))
                return false;
            try { return context.IsAdmittedMember != null && context.IsAdmittedMember(sender); }
            catch (Exception) { return false; }
        }

        private MultiplayerSaveHostRuntime TryBuild(ulong sender, byte[] data, int length,
            MultiplayerSaveReceiveContext context, RuntimeBuilder build)
        {
            long now = nowMilliseconds();
            if (build == null || !MayBuildFor(sender, data, length, context, now)) return null;
            attempted = true;
            nextAttemptAt = now + BindingRetryMilliseconds;
            attempts++;
            if (build(out MultiplayerSaveHostRuntime built, out string refusal) && built != null) return built;
            dropped.Note(sender, "a save request could not be served: " +
                (string.IsNullOrEmpty(refusal) ? "the host has no binding for this game" : refusal));
            return null;
        }

        // The cheapest refusal first, and the lobby last: it is asked only about a save request of this
        // session that a window and a role have not already refused. The window is taken only by an attempt,
        // so a stranger's requests never use up the one an admitted member is owed.
        private bool MayBuildFor(ulong sender, byte[] data, int length, MultiplayerSaveReceiveContext context,
            long now)
        {
            if (attempted && now < nextAttemptAt) return false;
            if (context == null || context.Session == null || !context.LocalIsHost) return false;
            if (sender == 0UL || sender == context.LocalActorSteamId ||
                sender == context.Session.HostSteamId)
                return false;
            if (!MultiplayerSaveReceiveGate.TryPeekKind(data, length, out MultiplayerSaveMessageKind kind,
                    out MultiplayerSaveSession named) ||
                kind != MultiplayerSaveMessageKind.SaveRequest || !context.Session.Equals(named))
                return false;
            return context.IsAdmittedMember != null && context.IsAdmittedMember(sender);
        }
    }
}
