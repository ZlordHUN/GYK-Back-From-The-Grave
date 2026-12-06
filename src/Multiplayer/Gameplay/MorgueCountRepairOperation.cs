using System;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer.Gameplay
{
    internal interface IMorgueCountRepairAdapter
    {
        double NowSeconds { get; }

        bool TryCapture(
            out MorgueCountRepairContext context,
            out int currentCount,
            out string error);

        bool IsCurrent(MorgueCountRepairContext context);
        int ReadCurrentCount(MorgueCountRepairContext context);
        void AddCountDelta(
            MorgueCountRepairContext context,
            int expectedOldCount,
            int desiredCount);
    }

    /// <summary>
    /// Opaque identity proof created by the game adapter. Its object token is
    /// the exact native world/session/character binding captured for a proposal.
    /// </summary>
    internal sealed class MorgueCountRepairContext
    {
        internal MorgueCountRepairContext(
            object nativeBinding,
            ulong actorSteamId,
            ulong lobbyId,
            ulong sessionEpoch,
            int threadId,
            double capturedAtSeconds)
        {
            NativeBinding = nativeBinding;
            ActorSteamId = actorSteamId;
            LobbyId = lobbyId;
            SessionEpoch = sessionEpoch;
            ThreadId = threadId;
            CapturedAtSeconds = capturedAtSeconds;
        }

        internal object NativeBinding { get; }
        internal ulong ActorSteamId { get; }
        internal ulong LobbyId { get; }
        internal ulong SessionEpoch { get; }
        internal int ThreadId { get; }
        internal double CapturedAtSeconds { get; }
    }

    internal enum MorgueCountRepairConfirmation
    {
        Applied,
        Rejected,
        Uncertain
    }

    /// <summary>
    /// Two-step, expiring operation for an explicitly supplied morgue count.
    /// This never discovers corpses; it only changes the one campaign scalar
    /// after the adapter revalidates its captured host/world binding.
    /// </summary>
    internal sealed class MorgueCountRepairOperation
    {
        internal const double ProposalLifetimeSeconds = 60d;
        internal const string CounterKey = "cur_bodies_count";

        private MorgueCountRepairProposal pending;

        private sealed class MorgueCountRepairProposal
        {
            public MorgueCountRepairContext Context;
            public int OldCount;
            public int DesiredCount;
            public double ExpiresAtSeconds;
        }

        public bool HasPendingProposal => pending != null;
        public int PendingOldCount => pending?.OldCount ?? 0;
        public int PendingDesiredCount => pending?.DesiredCount ?? 0;

        public bool TryReadStatus(
            IMorgueCountRepairAdapter adapter,
            out int currentCount,
            out string error)
        {
            currentCount = 0;
            error = string.Empty;
            if (adapter == null ||
                !adapter.TryCapture(
                    out MorgueCountRepairContext context,
                    out currentCount,
                    out error) ||
                context == null || !adapter.IsCurrent(context))
            {
                currentCount = 0;
                if (string.IsNullOrEmpty(error))
                    error = "The current host world is not ready.";
                return false;
            }

            int confirmed = adapter.ReadCurrentCount(context);
            if (!IsValidCount(confirmed) || confirmed != currentCount ||
                !adapter.IsCurrent(context))
            {
                currentCount = 0;
                error = "The morgue count or host world changed while reading it.";
                return false;
            }

            currentCount = confirmed;
            return true;
        }

        /// <param name="census">
        /// Optional read-only corpse census. When supplied and unknown, the
        /// proposal is refused. A null census leaves the explicit repair unchanged.
        /// </param>
        public bool TryPropose(
            IMorgueCountRepairAdapter adapter,
            int desiredCount,
            out int oldCount,
            out string error,
            CorpseCensusResult census = null)
        {
            // A new repair attempt always replaces any older confirmation.
            pending = null;
            oldCount = 0;
            error = string.Empty;
            if (!IsValidCount(desiredCount))
            {
                error = "The supplied count must be a whole number from 0 to 1000000.";
                return false;
            }
            if (census != null && !census.IsKnown)
            {
                error = "The corpse census is unknown, so the repair is refused: " +
                        census.Reason;
                return false;
            }
            if (adapter == null ||
                !adapter.TryCapture(
                    out MorgueCountRepairContext context,
                    out oldCount,
                    out error) ||
                context == null || !IsValidCount(oldCount) ||
                !adapter.IsCurrent(context))
            {
                oldCount = 0;
                if (string.IsNullOrEmpty(error))
                    error = "The current host world is not ready.";
                return false;
            }

            int confirmed = adapter.ReadCurrentCount(context);
            double now = adapter.NowSeconds;
            if (!IsValidCount(confirmed) || confirmed != oldCount ||
                !IsFinite(now) || now < context.CapturedAtSeconds ||
                !adapter.IsCurrent(context))
            {
                oldCount = 0;
                error = "The morgue count or host world changed while preparing the repair.";
                return false;
            }
            if (confirmed == desiredCount)
            {
                oldCount = confirmed;
                error = "The shared morgue count already has that value.";
                return false;
            }

            pending = new MorgueCountRepairProposal
            {
                Context = context,
                OldCount = confirmed,
                DesiredCount = desiredCount,
                ExpiresAtSeconds = now + ProposalLifetimeSeconds
            };
            oldCount = confirmed;
            return true;
        }

        public MorgueCountRepairConfirmation Confirm(
            IMorgueCountRepairAdapter adapter,
            out int oldCount,
            out int desiredCount,
            out string error)
        {
            oldCount = 0;
            desiredCount = 0;
            error = string.Empty;
            MorgueCountRepairProposal proposal = pending;
            if (proposal == null)
            {
                error = "There is no pending morgue count repair.";
                return MorgueCountRepairConfirmation.Rejected;
            }

            oldCount = proposal.OldCount;
            desiredCount = proposal.DesiredCount;
            double now = adapter?.NowSeconds ?? double.NaN;
            if (adapter == null || !IsFinite(now) ||
                now < proposal.Context.CapturedAtSeconds ||
                now > proposal.ExpiresAtSeconds)
            {
                pending = null;
                error = "The morgue count repair expired; prepare it again.";
                return MorgueCountRepairConfirmation.Rejected;
            }

            if (!adapter.IsCurrent(proposal.Context))
            {
                if (ReferenceEquals(pending, proposal))
                    pending = null;
                error = "The host, character, world, or session changed; prepare the repair again.";
                return MorgueCountRepairConfirmation.Rejected;
            }

            int current = adapter.ReadCurrentCount(proposal.Context);
            if (!IsValidCount(current) || current != proposal.OldCount)
            {
                if (ReferenceEquals(pending, proposal))
                    pending = null;
                error = "The morgue count changed after the proposal; inspect status and prepare again.";
                return MorgueCountRepairConfirmation.Rejected;
            }

            // Revalidate after the scalar read and immediately before consuming
            // the proposal. The production adapter closes its native Steam query
            // with passive exact-reference checks.
            now = adapter.NowSeconds;
            if (!IsFinite(now) || now < proposal.Context.CapturedAtSeconds ||
                now > proposal.ExpiresAtSeconds ||
                !adapter.IsCurrent(proposal.Context) ||
                adapter.ReadCurrentCount(proposal.Context) != proposal.OldCount ||
                !ReferenceEquals(pending, proposal))
            {
                if (ReferenceEquals(pending, proposal))
                    pending = null;
                error = "The host, world, or morgue count changed before confirmation; prepare again.";
                return MorgueCountRepairConfirmation.Rejected;
            }

            // Consume before entering GameRes.Add: Harmony publication callbacks
            // can re-enter command/UI code, and a thrown callback may occur after
            // the scalar has already changed. Never retry that mutation blindly.
            pending = null;
            try
            {
                adapter.AddCountDelta(
                    proposal.Context,
                    proposal.OldCount,
                    proposal.DesiredCount);
                int installed = adapter.ReadCurrentCount(proposal.Context);
                if (installed == proposal.DesiredCount)
                    return MorgueCountRepairConfirmation.Applied;

                error = "The write ran, but the resulting morgue count could not be confirmed. " +
                        "Run status and inspect this key before trying again.";
                return MorgueCountRepairConfirmation.Uncertain;
            }
            catch (Exception)
            {
                error = "The write callback failed; the morgue count may already have changed. " +
                        "Run status and inspect this key before trying again.";
                return MorgueCountRepairConfirmation.Uncertain;
            }
        }

        public bool Cancel()
        {
            bool hadPending = pending != null;
            pending = null;
            return hadPending;
        }

        internal static bool IsValidCount(int value)
        {
            return value >= 0 && value <= 1000000;
        }

        internal static bool IsValidCount(float value)
        {
            return StateOwnershipPolicy.IsValidPlayerGameResCampaignValue(
                CounterKey,
                value);
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }
    }
}
