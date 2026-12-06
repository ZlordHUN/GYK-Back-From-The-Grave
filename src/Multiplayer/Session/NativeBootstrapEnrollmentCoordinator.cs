using System;
using System.Collections.Generic;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The exact frozen new-game attempt an enrollment exchange belongs to. Every
    /// opcode-127 frame repeats this tuple; a frame for any other lobby, host,
    /// epoch, world generation, load, or roster is ignored.
    /// </summary>
    internal sealed class NativeBootstrapEnrollmentAttempt
    {
        private readonly ulong[] roster;

        private NativeBootstrapEnrollmentAttempt(ulong lobbyId, ulong hostSteamId,
            ulong sessionEpoch, ulong worldGenerationId, ulong loadId,
            ulong[] ownedRoster)
        {
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            SessionEpoch = sessionEpoch;
            WorldGenerationId = worldGenerationId;
            LoadId = loadId;
            roster = ownedRoster;
        }

        internal ulong LobbyId { get; }
        internal ulong HostSteamId { get; }
        internal ulong SessionEpoch { get; }
        internal ulong WorldGenerationId { get; }
        internal ulong LoadId { get; }
        internal int RosterCount => roster.Length;
        internal ulong GetRosterMember(int index) => roster[index];
        internal ulong[] CopyRoster() => (ulong[])roster.Clone();
        internal bool Contains(ulong steamId) =>
            steamId != 0UL && Array.BinarySearch(roster, steamId) >= 0;

        internal static bool TryCreate(ulong lobbyId, ulong hostSteamId,
            ulong sessionEpoch, ulong worldGenerationId, ulong loadId,
            IReadOnlyList<ulong> acceptedRoster,
            out NativeBootstrapEnrollmentAttempt attempt)
        {
            attempt = null;
            if (lobbyId == 0UL || hostSteamId == 0UL || sessionEpoch == 0UL ||
                worldGenerationId == 0UL || loadId == 0UL || acceptedRoster == null ||
                acceptedRoster.Count < NativeBootstrapEnrollmentCodec.MinimumRosterCount ||
                acceptedRoster.Count > NativeBootstrapEnrollmentCodec.MaximumRosterCount)
                return false;
            var frozen = new ulong[acceptedRoster.Count];
            for (int i = 0; i < frozen.Length; i++) frozen[i] = acceptedRoster[i];
            Array.Sort(frozen);
            bool host = false;
            for (int i = 0; i < frozen.Length; i++)
            {
                if (frozen[i] == 0UL || i > 0 && frozen[i] == frozen[i - 1]) return false;
                host |= frozen[i] == hostSteamId;
            }
            if (!host) return false;
            attempt = new NativeBootstrapEnrollmentAttempt(lobbyId, hostSteamId,
                sessionEpoch, worldGenerationId, loadId, frozen);
            return true;
        }

        internal bool MatchesFrame(NativeBootstrapEnrollmentCodec.Frame frame) =>
            frame != null && frame.LobbyId == LobbyId &&
            frame.HostSteamId == HostSteamId && frame.SessionEpoch == SessionEpoch &&
            frame.WorldGenerationId == WorldGenerationId && frame.LoadId == LoadId;

        internal bool SameRoster(ulong[] candidate)
        {
            if (candidate == null || candidate.Length != roster.Length) return false;
            for (int i = 0; i < roster.Length; i++)
                if (candidate[i] != roster[i]) return false;
            return true;
        }

        internal bool SameIdentity(NativeBootstrapEnrollmentAttempt other) =>
            SameTuple(other) && SameRoster(other.roster);

        /// <summary>The same world-entry attempt, whatever roster it names.</summary>
        internal bool SameTuple(NativeBootstrapEnrollmentAttempt other) =>
            other != null && other.LobbyId == LobbyId &&
            other.HostSteamId == HostSteamId && other.SessionEpoch == SessionEpoch &&
            other.WorldGenerationId == WorldGenerationId && other.LoadId == LoadId;
    }

    /// <summary>Plain transport seam; the production adapter is the Steam P2P manager.</summary>
    internal interface INativeBootstrapEnrollmentTransport
    {
        bool TrySendEnrollment(ulong recipientSteamId, byte[] frame,
            Func<bool> stillCurrent);
    }


    /// <summary>
    /// What one opcode-127 enrollment produces. A bootstrap enrollment enrolls
    /// every accepted entrant of a new campaign after H1 and publishes H2. A
    /// newcomer enrollment enrolls only the never-enrolled members of an
    /// existing campaign's session roster and publishes the next continuation
    /// of the campaign head. Each purpose uses its own frame kinds.
    /// </summary>
    internal enum NativeBootstrapEnrollmentPurpose : byte
    {
        Bootstrap = 1,
        Newcomer = 2
    }

    /// <summary>
    /// Host and entrant state machines for the opcode-127 enrollment exchange.
    /// <list type="bullet">
    /// <item>A bootstrap enrollment prepares every accepted entrant of one
    /// exact new-game attempt after H1, and its owner publishes H2.</item>
    /// <item>A newcomer enrollment prepares only the listed never-enrolled
    /// members of an existing campaign's frozen roster against the campaign
    /// head, and its owner publishes the next continuation.</item>
    /// </list>
    /// The host admits each entrant's fresh body through an injected strict
    /// admission adapter and hands the complete admitted set to its owner for
    /// publication from the main-thread pump. It then announces the exact
    /// published reference (H2 or the continuation, always the base's next
    /// revision). An entrant produces its own fresh body once per exact
    /// prepare and records the announced reference. Each purpose sends and
    /// accepts only its own frame kinds. Neither side treats a frame, a send,
    /// or a notice as install, selection, or gameplay authority.
    /// <para>
    /// Rules: one host enrollment runs per exact attempt tuple, so request
    /// identities never change within an attempt; every enrollment mints its
    /// own admission owner token, so admissions from another enrollment can
    /// never satisfy its publication. Once every entrant is admitted only the
    /// owner decides the outcome: later entrant refusals are recorded per slot
    /// and reported, never broadcast. The owner announces the published
    /// revision as soon as it is durably committed; from then on the
    /// enrollment is fenced by the
    /// owner's post-commit (session-level) check instead of its pre-commit
    /// fence, and no failure is ever reported to entrants as a pre-commit
    /// refusal. A published entrant ignores host refusals; its later
    /// checkpoint acquisition has its own fences. Session teardown retires
    /// both roles silently: each owner must observe the teardown through its
    /// own session fences. The receive boundary drops frames no active
    /// enrollment expects before decoding them, so a duplicate or conflicting
    /// profile from an already admitted entrant is ignored rather than
    /// failing the enrollment. A malformed or undecodable frame from the
    /// peer an unpublished enrollment exchanges with spends that enrollment's
    /// <see cref="UndecodableFrameBudget"/>, and the frame that exceeds it
    /// ends the enrollment visibly (see <see cref="TrySpendUndecodableFrame"/>).
    /// </para>
    /// </summary>
    internal static class NativeBootstrapEnrollmentCoordinator
    {
        internal const double PrepareResendSeconds = 5.0;
        internal const double PublishedResendSeconds = 5.0;
        internal const double HostEnrollmentDeadlineSeconds = 120.0;
        internal const double HostPublicationDeadlineSeconds = 60.0;
        internal const double EntrantPrepareDeadlineSeconds = 300.0;
        /// <summary>
        /// An entrant that already sent its profile waits at least as long as
        /// the host may still collect the other entrants' profiles and then
        /// publish, plus a transport margin.
        /// </summary>
        internal const double EntrantPublishDeadlineSeconds =
            HostEnrollmentDeadlineSeconds + HostPublicationDeadlineSeconds + 60.0;
        /// <summary>
        /// A published notice is resent for as long as any entrant can still be
        /// waiting for it, so a lost or transiently refused notice is retried
        /// while the lobby remains open. The entrant's own publish wait is the
        /// finite bound; after it every entrant has retired.
        /// </summary>
        internal const double HostPublishedAnnouncementSeconds =
            EntrantPublishDeadlineSeconds;

        /// <summary>
        /// Malformed or undecodable frames one enrollment tolerates from the
        /// peer it exchanges with (a host from its entrants, an entrant from
        /// its host) before it ends; the frame that exceeds the budget ends it.
        /// The lane is reliable and ordered, so a correct peer sends none, and
        /// a legitimate retry is a valid frame that never spends the budget.
        /// The budget therefore only bounds what a faulty or hostile peer can
        /// make this side peek at and, for a profile, copy and hash: at most
        /// this many bodies of 64 KiB per enrollment. Eight matches the other
        /// small per-peer allowances (running-join requests remembered per peer),
        /// sits above the three transient lobby-session failures tolerated and
        /// below the sixteen stale answers a baseline lane tolerates.
        /// </summary>
        internal const int UndecodableFrameBudget = 8;

        /// <summary>
        /// A running join's committed newcomer enrollment is kept for redelivery
        /// of its publication notice, outside the one active host slot, until
        /// the newcomer confirms it installed the published revision or the
        /// bounds below end it. The notice is resent every
        /// <see cref="PublishedResendSeconds"/>, at most
        /// <see cref="MaxRedeliverySends"/> times in all (the first included)
        /// and for no longer than <see cref="RedeliveryWindowSeconds"/>, and
        /// at most <see cref="MaxRedeliveryEntries"/> newcomers (the other
        /// members of the largest roster) are held, one entry each. Every
        /// resend carries the same bytes as the first: the same request,
        /// bootstrap and reference, never a second enrollment or revision.
        /// </summary>
        internal const double RedeliveryWindowSeconds = 120.0;
        internal const int MaxRedeliverySends =
            (int)(RedeliveryWindowSeconds / PublishedResendSeconds) + 1;
        internal const int MaxRedeliveryEntries = 3;

        private static readonly object Gate = new object();
        private static readonly List<HostEnrollment> redeliveries = new List<HostEnrollment>();
        private static HostEnrollment activeHost;
        private static EntrantEnrollment activeEntrant;
        private static NativeBootstrapEnrollmentAttempt lastHostAttempt;

        internal enum HostState
        {
            Preparing,
            Admitted,
            Published,
            Failed,
            Retired
        }

        internal enum EntrantState
        {
            AwaitingPrepare,
            AwaitingReturningDecision,
            ProfileSent,
            Published,
            Failed,
            Retired
        }

        /// <summary>
        /// Strict admission seam. A successful admission must bind to the
        /// enrollment's own <see cref="HostEnrollment.AdmissionOwner"/>.
        /// </summary>
        internal delegate bool AdmitEntrantProfile(HostEnrollment enrollment,
            ulong entrantSteamId, byte[] uploadedBody,
            out INativeBootstrapEntrantAdmission admission, out string refusal);

        internal delegate bool ProduceEntrantProfile(ulong localSteamId,
            float x, float y, float z, out byte[] body,
            out NativeBootstrapEnrollmentRefusal refusalCode, out string refusal);

        internal sealed class HostRequest
        {
            /// <summary>Bootstrap unless set; see <see cref="NativeBootstrapEnrollmentPurpose"/>.</summary>
            internal NativeBootstrapEnrollmentPurpose Purpose { get; set; } =
                NativeBootstrapEnrollmentPurpose.Bootstrap;
            /// <summary>
            /// Newcomer purpose only: the never-enrolled roster members to
            /// enroll. A bootstrap enrollment enrolls every non-host roster
            /// member and must leave this null.
            /// </summary>
            internal IReadOnlyList<ulong> Entrants { get; set; }
            internal NativeBootstrapEnrollmentAttempt Attempt { get; set; }
            internal Guid BootstrapId { get; set; }
            internal CampaignRevisionReference H1Reference { get; set; }
            internal float X { get; set; }
            internal float Y { get; set; }
            internal float Z { get; set; }
            /// <summary>
            /// Optional shorter deadlines for an owner whose own wait is bounded,
            /// such as a running join; zero keeps the defaults. Neither may
            /// exceed its default, which the entrant's publish wait is sized for.
            /// </summary>
            internal double EnrollmentDeadlineSeconds { get; set; }
            internal double PublicationDeadlineSeconds { get; set; }
            internal Func<bool> IsOwnerCurrent { get; set; }
            internal INativeBootstrapEnrollmentTransport Transport { get; set; }
            internal AdmitEntrantProfile Admit { get; set; }
            /// <summary>
            /// Runs once from the main-thread pump after every entrant is
            /// admitted. The owner publishes H2 (bootstrap) or the next
            /// continuation (newcomer) from the admitted set and then calls
            /// <see cref="TryAnnouncePublished"/> as soon as it is durable, or
            /// <see cref="FailHost"/> if nothing was committed.
            /// </summary>
            internal Action<HostEnrollment> OnAllAdmitted { get; set; }
            internal Action<HostEnrollment, string> OnFailure { get; set; }
            /// <summary>
            /// Newcomer purpose only: the host's authoritative returning-claim
            /// decision over its own committed head/store. Null refuses every
            /// claim; no peer claim is inferred.
            /// </summary>
            internal Func<ulong, CharacterRecordLineage, CharacterRecordDecision>
                DecideReturningRecord { get; set; }
            /// <summary>Optional report of an entrant refusal after admission.</summary>
            internal Action<HostEnrollment, ulong, NativeBootstrapEnrollmentRefusal>
                OnEntrantRefusedAfterAdmission { get; set; }
            /// <summary>
            /// Optional live-recipient check. A peer that fails it (for example,
            /// it left the lobby) is sent nothing, not even a terminal refusal.
            /// </summary>
            internal Func<ulong, bool> IsRecipientCurrent { get; set; }
        }

        internal sealed class HostEnrollment
        {
            private readonly Dictionary<ulong, EntrantSlot> slots;
            private int publicationDispatched;
            private int ownerHandedOff;
            private int undecodableFrames;
            private Func<bool> ownerCurrent;
            internal readonly ReturningPeerClaimTransport ReturningClaims =
                new ReturningPeerClaimTransport();
            internal readonly Func<ulong, CharacterRecordLineage, CharacterRecordDecision>
                DecideReturningRecord;

            internal HostEnrollment(HostRequest request, ulong[] frozenEntrants, double now)
            {
                Purpose = request.Purpose;
                Attempt = request.Attempt;
                BootstrapId = request.BootstrapId;
                H1Reference = request.H1Reference;
                X = request.X;
                Y = request.Y;
                Z = request.Z;
                AdmissionOwner = new object();
                ownerCurrent = request.IsOwnerCurrent;
                Transport = request.Transport;
                Admit = request.Admit;
                OnAllAdmitted = request.OnAllAdmitted;
                OnFailure = request.OnFailure;
                OnEntrantRefusedAfterAdmission = request.OnEntrantRefusedAfterAdmission;
                IsRecipientCurrent = request.IsRecipientCurrent;
                DecideReturningRecord = request.DecideReturningRecord;
                StartedAt = now;
                Deadline = now + (request.EnrollmentDeadlineSeconds > 0.0
                    ? request.EnrollmentDeadlineSeconds : HostEnrollmentDeadlineSeconds);
                PublicationWindowSeconds = request.PublicationDeadlineSeconds > 0.0
                    ? request.PublicationDeadlineSeconds : HostPublicationDeadlineSeconds;
                slots = new Dictionary<ulong, EntrantSlot>();
                if (Purpose == NativeBootstrapEnrollmentPurpose.Newcomer)
                {
                    // TryBeginHost froze the list once and proved every entry is a
                    // distinct non-host member of the attempt's frozen roster.
                    foreach (ulong newcomer in frozenEntrants)
                        slots.Add(newcomer, new EntrantSlot(Guid.NewGuid()));
                }
                else
                {
                    for (int i = 0; i < Attempt.RosterCount; i++)
                    {
                        ulong member = Attempt.GetRosterMember(i);
                        if (member == Attempt.HostSteamId) continue;
                        slots.Add(member, new EntrantSlot(Guid.NewGuid()));
                    }
                }
                State = HostState.Preparing;
            }

            internal NativeBootstrapEnrollmentPurpose Purpose { get; }
            /// <summary>The committed base: H1, or the campaign head for a newcomer.</summary>
            internal CampaignRevisionReference BaseReference => H1Reference;
            /// <summary>The announced next revision: H2, or the newcomer continuation.</summary>
            internal CampaignRevisionReference PublishedReference => H2Reference;
            internal NativeBootstrapEnrollmentAttempt Attempt { get; }
            internal Guid BootstrapId { get; }
            internal CampaignRevisionReference H1Reference { get; }
            internal float X { get; }
            internal float Y { get; }
            internal float Z { get; }
            /// <summary>
            /// A token minted for this enrollment alone. Admissions bind to it
            /// and publication requires it, so an admission from any other
            /// enrollment can never satisfy this one.
            /// </summary>
            internal object AdmissionOwner { get; }
            /// <summary>
            /// The pre-commit owner fence, replaced at announcement by the
            /// owner's post-commit fence.
            /// </summary>
            internal Func<bool> IsOwnerCurrent => Volatile.Read(ref ownerCurrent);
            internal void SwitchToPostCommitOwner(Func<bool> postCommitOwner) =>
                Volatile.Write(ref ownerCurrent, postCommitOwner);
            internal bool TryClaimOwnerHandOff() =>
                Interlocked.CompareExchange(ref ownerHandedOff, 1, 0) == 0;
            /// <summary>Malformed or undecodable frames charged to this enrollment so far.</summary>
            internal int UndecodableFrameCount => Volatile.Read(ref undecodableFrames);
            internal int SpendUndecodableFrame() => Interlocked.Increment(ref undecodableFrames);
            internal INativeBootstrapEnrollmentTransport Transport { get; }
            internal AdmitEntrantProfile Admit { get; }
            internal Action<HostEnrollment> OnAllAdmitted { get; }
            internal Action<HostEnrollment, string> OnFailure { get; }
            internal Action<HostEnrollment, ulong, NativeBootstrapEnrollmentRefusal>
                OnEntrantRefusedAfterAdmission { get; }
            internal Func<ulong, bool> IsRecipientCurrent { get; }
            internal double StartedAt { get; }

            internal bool CanSendTo(ulong entrant)
            {
                Func<ulong, bool> recipientCurrent = IsRecipientCurrent;
                if (recipientCurrent == null) return true;
                try { return recipientCurrent(entrant); }
                catch (Exception) { return false; }
            }
            internal double Deadline { get; }
            /// <summary>How long the owner may take to publish once all are admitted.</summary>
            internal double PublicationWindowSeconds { get; }
            internal double AdmittedAt { get; set; }
            internal double PublicationDeadline { get; set; }
            internal double PublishedAt { get; set; }
            internal HostState State { get; set; }
            internal CampaignRevisionReference H2Reference { get; set; }
            internal string FailureReason { get; set; }
            internal int EntrantCount => slots.Count;
            internal bool IsPublicationDispatchPending =>
                State == HostState.Admitted && Volatile.Read(ref publicationDispatched) == 0;

            internal bool TryClaimPublicationDispatch() =>
                State == HostState.Admitted &&
                Interlocked.CompareExchange(ref publicationDispatched, 1, 0) == 0;

            internal bool TryGetSlot(ulong entrant, out EntrantSlot slot) =>
                slots.TryGetValue(entrant, out slot);

            internal IEnumerable<KeyValuePair<ulong, EntrantSlot>> Slots => slots;

            internal bool AllAdmitted
            {
                get
                {
                    foreach (EntrantSlot slot in slots.Values)
                        if (slot.Admission == null) return false;
                    return slots.Count > 0;
                }
            }

            /// <summary>Admissions in ascending entrant Steam-ID order.</summary>
            internal IReadOnlyList<INativeBootstrapEntrantAdmission> CopyAdmissions()
            {
                var keys = new List<ulong>(slots.Keys);
                keys.Sort();
                var result = new List<INativeBootstrapEntrantAdmission>(keys.Count);
                foreach (ulong key in keys)
                {
                    INativeBootstrapEntrantAdmission admission = slots[key].Admission;
                    if (admission == null) return null;
                    result.Add(admission);
                }
                return result.AsReadOnly();
            }

            internal bool IsCurrent()
            {
                if (State == HostState.Failed || State == HostState.Retired) return false;
                Func<bool> current = IsOwnerCurrent;
                try { return current != null && current(); }
                catch (Exception) { return false; }
            }
        }

        internal sealed class EntrantSlot
        {
            internal EntrantSlot(Guid requestId)
            {
                RequestId = requestId;
                LastSent = double.NegativeInfinity;
                LastPublishedSent = double.NegativeInfinity;
            }

            internal Guid RequestId { get; }
            internal double LastSent { get; set; }
            internal double LastPublishedSent { get; set; }
            internal byte[] AdmittedBody { get; set; }
            internal byte[] ReturningClaim { get; set; }
            internal ReturningPeerClaimExchangeDecision ReturningDecision { get; set; }
            internal INativeBootstrapEntrantAdmission Admission { get; set; }
            internal bool PublishedAcknowledged { get; set; }
            /// <summary>Notices sent for this entrant, the first included.</summary>
            internal int PublishedSends { get; set; }
            /// <summary>An entrant refusal received after every entrant was admitted.</summary>
            internal NativeBootstrapEnrollmentRefusal? RefusedAfterAdmission { get; set; }
        }

        internal sealed class EntrantRequest
        {
            /// <summary>Bootstrap unless set; the entrant accepts only its purpose's kinds.</summary>
            internal NativeBootstrapEnrollmentPurpose Purpose { get; set; } =
                NativeBootstrapEnrollmentPurpose.Bootstrap;
            internal NativeBootstrapEnrollmentAttempt Attempt { get; set; }
            internal ulong LocalSteamId { get; set; }
            internal Func<bool> IsOwnerCurrent { get; set; }
            /// <summary>
            /// Optional: whether the host may still receive a frame. A host
            /// that left the lobby receives nothing, not even a refusal.
            /// </summary>
            internal Func<ulong, bool> IsHostRecipientCurrent { get; set; }
            internal INativeBootstrapEnrollmentTransport Transport { get; set; }
            internal ProduceEntrantProfile Produce { get; set; }
            internal Action<EntrantEnrollment> OnPublished { get; set; }
            internal Action<EntrantEnrollment, string> OnFailure { get; set; }
            /// <summary>
            /// Newcomer purpose only: this entrant's exact 105-byte recorded
            /// claim, or null. It is sent to the host and verified against the
            /// host's returned decision before the caller uses it.
            /// </summary>
            internal byte[] ReturningClaim { get; set; }
            /// <summary>Runs after a verified return decision; never for a mismatch.</summary>
            internal Action<EntrantEnrollment, double> OnReturningDecisionVerified { get; set; }
        }

        internal sealed class EntrantEnrollment
        {
            private byte[] body;
            private int undecodableFrames;
            private readonly byte[] returningClaim;

            internal EntrantEnrollment(EntrantRequest request, double now)
            {
                Purpose = request.Purpose;
                Attempt = request.Attempt;
                LocalSteamId = request.LocalSteamId;
                IsOwnerCurrent = request.IsOwnerCurrent;
                IsHostRecipientCurrent = request.IsHostRecipientCurrent;
                Transport = request.Transport;
                Produce = request.Produce;
                OnPublished = request.OnPublished;
                OnFailure = request.OnFailure;
                OnReturningDecisionVerified = request.OnReturningDecisionVerified;
                returningClaim = request.ReturningClaim == null
                    ? null : (byte[])request.ReturningClaim.Clone();
                Deadline = now + EntrantPrepareDeadlineSeconds;
                State = EntrantState.AwaitingPrepare;
            }

            internal NativeBootstrapEnrollmentPurpose Purpose { get; }
            /// <summary>The committed base: H1, or the campaign head for a newcomer.</summary>
            internal CampaignRevisionReference BaseReference => H1Reference;
            /// <summary>The announced next revision: H2, or the newcomer continuation.</summary>
            internal CampaignRevisionReference PublishedReference => H2Reference;
            internal NativeBootstrapEnrollmentAttempt Attempt { get; }
            internal ulong LocalSteamId { get; }
            internal Func<bool> IsOwnerCurrent { get; }
            internal Func<ulong, bool> IsHostRecipientCurrent { get; }
            internal INativeBootstrapEnrollmentTransport Transport { get; }
            internal ProduceEntrantProfile Produce { get; }

            internal bool CanSendToHost()
            {
                Func<ulong, bool> recipientCurrent = IsHostRecipientCurrent;
                if (recipientCurrent == null) return true;
                try { return recipientCurrent(Attempt.HostSteamId); }
                catch (Exception) { return false; }
            }
            internal Action<EntrantEnrollment> OnPublished { get; }
            internal Action<EntrantEnrollment, string> OnFailure { get; }
            internal Action<EntrantEnrollment, double> OnReturningDecisionVerified { get; }
            internal byte[] CopyReturningClaim() =>
                returningClaim == null ? null : (byte[])returningClaim.Clone();
            internal ReturningPeerClaimVerification ReturningClaimVerification { get; private set; } =
                ReturningPeerClaimVerification.NoClaim;
            internal ReturningPeerClaimDisposition ReturningClaimDisposition { get; private set; } =
                ReturningPeerClaimDisposition.NoClaim;
            internal CampaignRevisionReference ReturningDecidedHead { get; private set; }
            internal bool HasVerifiedReturningDecision { get; private set; }
            internal float PrepareX { get; private set; }
            internal float PrepareY { get; private set; }
            internal float PrepareZ { get; private set; }
            internal void SetPreparePosition(float x, float y, float z)
            {
                PrepareX = x;
                PrepareY = y;
                PrepareZ = z;
            }
            internal void SetReturningClaimVerification(
                ReturningPeerClaimVerification verification,
                ReturningPeerClaimDisposition disposition,
                CampaignRevisionReference decidedHead)
            {
                ReturningClaimVerification = verification;
                ReturningClaimDisposition = disposition;
                ReturningDecidedHead = decidedHead;
                HasVerifiedReturningDecision = true;
            }
            internal double Deadline { get; set; }
            internal EntrantState State { get; set; }
            internal Guid RequestId { get; set; }
            internal Guid BootstrapId { get; set; }
            internal CampaignRevisionReference H1Reference { get; set; }
            internal CampaignRevisionReference H2Reference { get; set; }
            internal string FailureReason { get; set; }
            /// <summary>The terminal refusal code the host sent, when this entrant was refused.</summary>
            internal NativeBootstrapEnrollmentRefusal? HostRefusal { get; set; }
            internal byte[] CopyBody() => body == null ? null : (byte[])body.Clone();
            internal void SetBody(byte[] produced) => body = (byte[])produced.Clone();
            /// <summary>Malformed or undecodable frames charged to this enrollment so far.</summary>
            internal int UndecodableFrameCount => Volatile.Read(ref undecodableFrames);
            internal int SpendUndecodableFrame() => Interlocked.Increment(ref undecodableFrames);

            internal bool IsCurrent()
            {
                if (State == EntrantState.Failed || State == EntrantState.Retired) return false;
                try { return IsOwnerCurrent != null && IsOwnerCurrent(); }
                catch (Exception) { return false; }
            }

            /// <summary>
            /// True only when this entrant has an announced published reference
            /// (H2, or the newcomer continuation) for exactly this attempt,
            /// enrollment identity, base, and reference. It is a gate for later
            /// checkpoint acquisition, not install or gameplay authority.
            /// </summary>
            internal bool IsExactPublishedH2(NativeBootstrapEnrollmentAttempt attempt,
                CampaignRevisionReference reference) =>
                State == EntrantState.Published && IsCurrent() &&
                Attempt.SameIdentity(attempt) && reference != null &&
                H2Reference != null && H2Reference.Equals(reference);
        }

        internal static HostEnrollment ActiveHost
        {
            get { lock (Gate) return activeHost; }
        }

        internal static EntrantEnrollment ActiveEntrant
        {
            get { lock (Gate) return activeEntrant; }
        }

        // ------------------------------------------------------------------ host

        internal static bool TryBeginHost(HostRequest request, double now,
            out HostEnrollment enrollment, out string error)
        {
            enrollment = null;
            error = "the native bootstrap host enrollment request is invalid";
            if (request == null || request.Attempt == null ||
                request.BootstrapId == Guid.Empty || request.H1Reference == null ||
                !IsValidBase(request.Purpose, request.H1Reference) ||
                !TryFreezeEntrants(request, out ulong[] frozenEntrants) ||
                request.IsOwnerCurrent == null || request.Transport == null ||
                request.Admit == null || request.OnAllAdmitted == null ||
                request.OnFailure == null || !IsPosition(request.X) ||
                !IsPosition(request.Y) || !IsPosition(request.Z) ||
                !IsDeadlineOverride(request.EnrollmentDeadlineSeconds,
                    HostEnrollmentDeadlineSeconds) ||
                !IsDeadlineOverride(request.PublicationDeadlineSeconds,
                    HostPublicationDeadlineSeconds))
                return false;
            var created = new HostEnrollment(request, frozenEntrants, now);
            if (created.EntrantCount == 0)
            {
                error = "a host enrollment requires at least one accepted entrant";
                return false;
            }
            lock (Gate)
            {
                if (activeHost != null && activeHost.State != HostState.Failed &&
                    activeHost.State != HostState.Retired)
                {
                    error = "another native bootstrap host enrollment is still active";
                    return false;
                }
                if (created.Attempt.SameTuple(lastHostAttempt))
                {
                    error = "a host enrollment already ran for this exact attempt";
                    return false;
                }
                activeHost = created;
                lastHostAttempt = created.Attempt;
            }
            if (!created.IsCurrent())
            {
                RetireHost(created);
                error = "the native bootstrap host enrollment owner changed before prepare";
                return false;
            }
            foreach (KeyValuePair<ulong, EntrantSlot> slot in created.Slots)
                SendPrepare(created, slot.Key, slot.Value, now);
            enrollment = created;
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Called by the host owner as soon as the published revision (H2, or
        /// the newcomer continuation) is durably committed from the exact
        /// admitted set, before any later host-local step. It must be exactly
        /// the next revision of the enrollment's base. A durable revision is a
        /// fact rather than an authority, so the pre-commit owner fence is not
        /// consulted; the enrollment switches to
        /// <paramref name="postCommitOwnerCurrent"/>, which fences every later
        /// notice and acknowledgement. Announces the revision to every entrant
        /// that did not refuse.
        /// </summary>
        internal static bool TryAnnouncePublished(HostEnrollment enrollment,
            CampaignRevisionReference h2Reference, Func<bool> postCommitOwnerCurrent,
            double now)
        {
            if (enrollment == null || h2Reference == null || postCommitOwnerCurrent == null ||
                h2Reference.CampaignId != enrollment.H1Reference.CampaignId ||
                h2Reference.Revision != enrollment.H1Reference.Revision + 1UL)
                return false;
            lock (Gate)
            {
                if (!ReferenceEquals(activeHost, enrollment) ||
                    enrollment.State != HostState.Admitted)
                    return false;
                enrollment.H2Reference = h2Reference;
                enrollment.SwitchToPostCommitOwner(postCommitOwnerCurrent);
                enrollment.State = HostState.Published;
                enrollment.PublishedAt = now;
            }
            foreach (KeyValuePair<ulong, EntrantSlot> slot in enrollment.Slots)
                if (!slot.Value.RefusedAfterAdmission.HasValue)
                    SendPublished(enrollment, slot.Key, slot.Value, now);
            return true;
        }

        /// <summary>
        /// Keeps one published newcomer enrollment for redelivery of its notice
        /// after its owner has finished with the active host slot (the
        /// running-join orchestrator frees that slot for the next newcomer at
        /// once). Only a published newcomer enrollment of exactly one newcomer
        /// qualifies. A newcomer holds one entry: an older one for the same
        /// newcomer is retired first, and when the table is full the oldest
        /// entry is retired. Returns false when nothing is held, in which case
        /// the caller retires the enrollment itself.
        /// </summary>
        internal static bool TryDetachPublishedForRedelivery(HostEnrollment enrollment)
        {
            if (enrollment == null) return false;
            lock (Gate)
            {
                if (enrollment.State != HostState.Published ||
                    enrollment.Purpose != NativeBootstrapEnrollmentPurpose.Newcomer ||
                    enrollment.H2Reference == null || enrollment.EntrantCount != 1)
                    return false;
                if (!ReferenceEquals(activeHost, enrollment) &&
                    !redeliveries.Contains(enrollment))
                    return false;
                if (ReferenceEquals(activeHost, enrollment)) activeHost = null;
                ulong newcomer = 0UL;
                foreach (KeyValuePair<ulong, EntrantSlot> slot in enrollment.Slots)
                    newcomer = slot.Key;
                if (redeliveries.Contains(enrollment)) return true;
                for (int i = redeliveries.Count - 1; i >= 0; i--)
                    if (HeldNewcomer(redeliveries[i]) == newcomer)
                        RemoveRedeliveryAt(i);
                while (redeliveries.Count >= MaxRedeliveryEntries) RemoveRedeliveryAt(0);
                redeliveries.Add(enrollment);
                return true;
            }
        }

        /// <summary>The published enrollments held for redelivery, oldest first.</summary>
        internal static int RedeliveryCount
        {
            get { lock (Gate) return redeliveries.Count; }
        }

        private static ulong HeldNewcomer(HostEnrollment held)
        {
            ulong newcomer = 0UL;
            foreach (KeyValuePair<ulong, EntrantSlot> slot in held.Slots) newcomer = slot.Key;
            return newcomer;
        }

        // Caller holds Gate.
        private static void RemoveRedeliveryAt(int index)
        {
            HostEnrollment removed = redeliveries[index];
            redeliveries.RemoveAt(index);
            if (removed.State != HostState.Failed) removed.State = HostState.Retired;
        }

        /// <summary>
        /// The newcomer reported it installed a campaign revision. When it is
        /// the published revision (or a later one of the same campaign, which
        /// contains it) the held enrollment is confirmed and retired, so the
        /// notice is never resent. Anything else changes nothing.
        /// </summary>
        internal static bool TryConfirmPublishedInstalled(ulong newcomer, Guid campaignId,
            ulong revision)
        {
            if (newcomer == 0UL || campaignId == Guid.Empty || revision == 0UL) return false;
            lock (Gate)
            {
                for (int i = 0; i < redeliveries.Count; i++)
                {
                    HostEnrollment held = redeliveries[i];
                    if (HeldNewcomer(held) != newcomer || held.H2Reference == null ||
                        held.H2Reference.CampaignId != campaignId ||
                        revision < held.H2Reference.Revision)
                        continue;
                    held.TryGetSlot(newcomer, out EntrantSlot slot);
                    if (slot != null) slot.PublishedAcknowledged = true;
                    RemoveRedeliveryAt(i);
                    return true;
                }
            }
            return false;
        }

        private static void PumpRedeliveries(double now)
        {
            HostEnrollment[] held;
            lock (Gate) held = redeliveries.ToArray();
            foreach (HostEnrollment enrollment in held)
            {
                ulong newcomer = HeldNewcomer(enrollment);
                EntrantSlot slot = null;
                bool done = enrollment.State != HostState.Published ||
                    now - enrollment.PublishedAt > RedeliveryWindowSeconds ||
                    !enrollment.IsCurrent() ||
                    !enrollment.TryGetSlot(newcomer, out slot) ||
                    slot.PublishedAcknowledged || slot.RefusedAfterAdmission.HasValue ||
                    !enrollment.CanSendTo(newcomer) ||
                    slot.PublishedSends >= MaxRedeliverySends;
                if (done)
                {
                    lock (Gate)
                    {
                        int index = redeliveries.IndexOf(enrollment);
                        if (index >= 0) RemoveRedeliveryAt(index);
                    }
                    continue;
                }
                if (now - slot.LastPublishedSent >= PublishedResendSeconds)
                    SendPublished(enrollment, newcomer, slot, now);
            }
        }

        /// <summary>
        /// Moves a published enrollment to a new post-commit owner exactly
        /// once, for example from the host Attempt that announced H2 to the
        /// session-scoped record of its released world. Only the exact
        /// expected current owner can be replaced; the enrollment's identity,
        /// notices, and acknowledgements are unchanged.
        /// </summary>
        internal static bool TryHandOffPublishedHostOwner(HostEnrollment enrollment,
            Func<bool> expectedOwner, Func<bool> replacementOwner)
        {
            if (enrollment == null || expectedOwner == null || replacementOwner == null)
                return false;
            lock (Gate)
            {
                if (!ReferenceEquals(activeHost, enrollment) ||
                    enrollment.State != HostState.Published ||
                    enrollment.H2Reference == null ||
                    !Equals(enrollment.IsOwnerCurrent, expectedOwner) ||
                    !enrollment.TryClaimOwnerHandOff())
                    return false;
                enrollment.SwitchToPostCommitOwner(replacementOwner);
            }
            return enrollment.IsCurrent();
        }

        /// <summary>
        /// Records that one entrant began acquiring the announced H2 (for
        /// example, its exact checkpoint request arrived), ending resends.
        /// </summary>
        internal static bool TryAcknowledgePublished(HostEnrollment enrollment,
            ulong entrantSteamId)
        {
            if (enrollment == null || !IsActiveHost(enrollment) ||
                enrollment.State != HostState.Published ||
                !enrollment.TryGetSlot(entrantSteamId, out EntrantSlot slot))
                return false;
            slot.PublishedAcknowledged = true;
            return true;
        }

        /// <summary>
        /// Ends a host enrollment. Before publication every entrant receives
        /// a terminal refusal and the owner's failure callback runs. A
        /// published enrollment is only retired: H2 is durable and published
        /// entrants ignore host refusals.
        /// </summary>
        internal static void FailHost(HostEnrollment enrollment, string reason,
            NativeBootstrapEnrollmentRefusal refusal =
                NativeBootstrapEnrollmentRefusal.AttemptRetired)
        {
            if (enrollment == null) return;
            bool notify;
            lock (Gate)
            {
                if (enrollment.State == HostState.Published)
                {
                    enrollment.State = HostState.Retired;
                    if (ReferenceEquals(activeHost, enrollment)) activeHost = null;
                    return;
                }
                notify = enrollment.State != HostState.Failed &&
                    enrollment.State != HostState.Retired;
                if (notify)
                {
                    enrollment.State = HostState.Failed;
                    enrollment.FailureReason = reason;
                }
                if (ReferenceEquals(activeHost, enrollment)) activeHost = null;
            }
            if (!notify) return;
            foreach (KeyValuePair<ulong, EntrantSlot> slot in enrollment.Slots)
                SendHostRefusal(enrollment, slot.Key, slot.Value, refusal);
            try { enrollment.OnFailure?.Invoke(enrollment, reason); }
            catch (Exception) { }
        }

        internal static void RetireHost(HostEnrollment enrollment)
        {
            if (enrollment == null) return;
            lock (Gate)
            {
                if (enrollment.State != HostState.Failed) enrollment.State = HostState.Retired;
                if (ReferenceEquals(activeHost, enrollment)) activeHost = null;
            }
        }

        private static void EndHostForLostOwner(HostEnrollment enrollment)
        {
            // An owner that is no longer current (departed cohort, retired
            // Attempt, changed session) ends an unpublished enrollment visibly:
            // entrants receive a terminal refusal instead of waiting for
            // deadlines. FailHost only retires a published enrollment.
            FailHost(enrollment, "the host enrollment owner is no longer current",
                NativeBootstrapEnrollmentRefusal.AttemptRetired);
        }

        internal static bool TryHandleHostProfile(ulong sender,
            NativeBootstrapEnrollmentCodec.Frame frame, double now, out string error)
        {
            error = "the entrant profile does not belong to an active host enrollment";
            HostEnrollment enrollment = ActiveHost;
            if (enrollment == null || frame == null ||
                frame.Kind != KindFor(enrollment.Purpose, NativeBootstrapEnrollmentKind.Profile) ||
                enrollment.State != HostState.Preparing)
                return false;
            if (!enrollment.IsCurrent())
            {
                EndHostForLostOwner(enrollment);
                return false;
            }
            if (!enrollment.Attempt.MatchesFrame(frame) || sender == 0UL ||
                frame.EntrantSteamId != sender ||
                !enrollment.TryGetSlot(sender, out EntrantSlot slot) ||
                frame.RequestId != slot.RequestId ||
                frame.BootstrapId != enrollment.BootstrapId ||
                !frame.H1Reference.Equals(enrollment.H1Reference))
            {
                error = "the entrant profile does not match the exact prepare request";
                return false;
            }

            if (enrollment.Purpose == NativeBootstrapEnrollmentPurpose.Newcomer &&
                slot.ReturningDecision?.Disposition != ReturningPeerClaimDisposition.NoClaim)
            {
                error = "the newcomer profile arrived before a verified no-claim decision";
                return false;
            }

            byte[] body = frame.CopyBody();
            if (slot.Admission != null)
            {
                if (BytesEqual(slot.AdmittedBody, body))
                {
                    error = string.Empty;
                    return true;
                }
                FailHost(enrollment, "an entrant uploaded a conflicting second fresh profile",
                    NativeBootstrapEnrollmentRefusal.ProtocolViolation);
                error = "conflicting duplicate entrant profile";
                return false;
            }

            INativeBootstrapEntrantAdmission admission = null;
            string refusal = "the entrant profile was not admitted";
            bool admitted;
            try
            {
                admitted = enrollment.Admit(enrollment, sender, body, out admission,
                    out refusal);
            }
            catch (Exception exception)
            {
                admitted = false;
                refusal = "entrant admission failed safely: " + exception.GetType().Name;
            }
            if (!IsActiveHost(enrollment) || enrollment.State != HostState.Preparing)
            {
                error = "the host enrollment changed during entrant admission";
                return false;
            }
            if (!enrollment.IsCurrent())
            {
                EndHostForLostOwner(enrollment);
                error = "the host enrollment owner changed during entrant admission";
                return false;
            }
            if (!admitted || admission == null ||
                admission.OwnerSteamId != sender ||
                !admission.IsBoundTo(enrollment.AdmissionOwner, enrollment.BootstrapId,
                    enrollment.H1Reference))
            {
                FailHost(enrollment, "entrant " + sender + " profile was refused: " + refusal,
                    NativeBootstrapEnrollmentRefusal.ProfileRejected);
                error = refusal;
                return false;
            }

            slot.Admission = admission;
            slot.AdmittedBody = body;
            if (enrollment.AllAdmitted)
            {
                // Publication is storage work; it runs from the pump, outside
                // the bounded receive path.
                enrollment.AdmittedAt = now;
                enrollment.PublicationDeadline = now + enrollment.PublicationWindowSeconds;
                enrollment.State = HostState.Admitted;
            }
            error = string.Empty;
            return true;
        }

        private static bool TryHandleHostClaim(ulong sender,
            NativeBootstrapEnrollmentCodec.Frame frame, double now, out string error)
        {
            error = "the returning claim does not belong to an active newcomer enrollment";
            HostEnrollment enrollment = ActiveHost;
            if (enrollment == null || frame == null ||
                frame.Kind != NativeBootstrapEnrollmentKind.NewcomerClaim ||
                enrollment.Purpose != NativeBootstrapEnrollmentPurpose.Newcomer ||
                (enrollment.State != HostState.Preparing &&
                 enrollment.State != HostState.Admitted))
                return false;
            if (!enrollment.IsCurrent())
            {
                EndHostForLostOwner(enrollment);
                return false;
            }
            if (!enrollment.Attempt.MatchesFrame(frame) || sender == 0UL ||
                frame.EntrantSteamId != sender ||
                !enrollment.TryGetSlot(sender, out EntrantSlot slot) ||
                frame.RequestId != slot.RequestId ||
                frame.BootstrapId != enrollment.BootstrapId ||
                !frame.H1Reference.Equals(enrollment.H1Reference))
            {
                error = "the returning claim does not match the exact newcomer request";
                return false;
            }
            byte[] claim = frame.CopyClaimBytes();
            if (slot.ReturningDecision != null)
            {
                // Both claims may be absent: repeated explicit no-claim frames
                // are idempotent just like repeated exact payloads. Keep the
                // shared byte comparator strict for digest-bearing call sites.
                bool sameClaim = claim == null
                    ? slot.ReturningClaim == null
                    : slot.ReturningClaim != null && BytesEqual(slot.ReturningClaim, claim);
                if (!sameClaim)
                {
                    FailHost(enrollment,
                        "an entrant sent a conflicting second returning claim",
                        NativeBootstrapEnrollmentRefusal.ProtocolViolation);
                    error = "conflicting duplicate returning claim";
                    return false;
                }
                SendReturningDecision(enrollment, sender, slot, now);
                error = string.Empty;
                return true;
            }
            ReturningPeerClaimExchangeDecision outcome =
                ReturningPeerClaimExchange.DecideHost(enrollment.ReturningClaims,
                    sender, slot, enrollment, slot.RequestId,
                    enrollment.H1Reference.CampaignId, claim, enrollment.H1Reference,
                    lineage => enrollment.DecideReturningRecord == null
                        ? CharacterRecordDecision.UnprovenAncestry
                        : enrollment.DecideReturningRecord(sender, lineage));
            slot.ReturningClaim = claim;
            slot.ReturningDecision = outcome;
            SendReturningDecision(enrollment, sender, slot, now);
            error = string.Empty;
            return true;
        }

        private static bool TryHandleHostRefusal(ulong sender,
            NativeBootstrapEnrollmentCodec.Frame frame)
        {
            HostEnrollment enrollment;
            bool detached;
            lock (Gate)
            {
                enrollment = FindHostRefusalEnrollmentLocked(sender, frame);
                detached = enrollment != null && !ReferenceEquals(activeHost, enrollment);
            }
            if (enrollment == null) return false;
            if (!enrollment.IsCurrent())
            {
                if (detached) RetireDetachedRedelivery(enrollment);
                else EndHostForLostOwner(enrollment);
                return false;
            }
            if (!IsExactHostRefusal(enrollment, sender, frame))
                return false;
            if (!enrollment.TryGetSlot(sender, out EntrantSlot slot))
                return false;
            if (enrollment.State == HostState.Preparing)
            {
                FailHost(enrollment, "entrant " + sender + " refused " +
                    PurposeText(enrollment.Purpose) + " enrollment: " + frame.Refusal,
                    NativeBootstrapEnrollmentRefusal.AttemptRetired);
                return true;
            }

            // Every entrant is already admitted: only the owner decides the
            // outcome. Record the refusal, stop announcing to that entrant,
            // and report it without failing or broadcasting.
            if (slot.RefusedAfterAdmission.HasValue) return true;
            slot.RefusedAfterAdmission = frame.Refusal;
            try { enrollment.OnEntrantRefusedAfterAdmission?.Invoke(enrollment, sender, frame.Refusal); }
            catch (Exception) { }
            return true;
        }

        private static bool IsExpectedHeldRefusalLocked(ulong sender,
            NativeBootstrapEnrollmentKind kind, ulong entrantSteamId, Guid requestId)
        {
            if (sender == 0UL || sender != entrantSteamId || requestId == Guid.Empty ||
                kind != NativeBootstrapEnrollmentKind.NewcomerRefusal)
                return false;
            foreach (HostEnrollment held in redeliveries)
                if (held.State == HostState.Published &&
                    held.Purpose == NativeBootstrapEnrollmentPurpose.Newcomer &&
                    held.TryGetSlot(sender, out EntrantSlot slot) &&
                    slot.RequestId == requestId && !slot.RefusedAfterAdmission.HasValue &&
                    !slot.PublishedAcknowledged)
                    return true;
            return false;
        }

        private static HostEnrollment FindHostRefusalEnrollmentLocked(ulong sender,
            NativeBootstrapEnrollmentCodec.Frame frame)
        {
            if (frame == null || sender == 0UL || frame.EntrantSteamId != sender) return null;
            HostEnrollment current = activeHost;
            if (IsExactHostRefusal(current, sender, frame)) return current;
            foreach (HostEnrollment held in redeliveries)
                if (held.State == HostState.Published &&
                    held.Purpose == NativeBootstrapEnrollmentPurpose.Newcomer &&
                    IsExactHostRefusal(held, sender, frame))
                    return held;
            return null;
        }

        private static bool IsExactHostRefusal(HostEnrollment enrollment, ulong sender,
            NativeBootstrapEnrollmentCodec.Frame frame)
        {
            if (enrollment == null || frame == null || frame.EntrantSteamId != sender ||
                frame.Kind != KindFor(enrollment.Purpose, NativeBootstrapEnrollmentKind.Refusal) ||
                (enrollment.State != HostState.Preparing &&
                 enrollment.State != HostState.Admitted &&
                 enrollment.State != HostState.Published) ||
                !enrollment.Attempt.MatchesFrame(frame) ||
                !enrollment.TryGetSlot(sender, out EntrantSlot slot) ||
                slot.RequestId != frame.RequestId || frame.RequestId == Guid.Empty ||
                frame.BootstrapId != enrollment.BootstrapId ||
                frame.H1Reference == null || !frame.H1Reference.Equals(enrollment.H1Reference) ||
                slot.RefusedAfterAdmission.HasValue)
                return false;
            return true;
        }

        private static void RetireDetachedRedelivery(HostEnrollment enrollment)
        {
            lock (Gate)
            {
                int index = redeliveries.IndexOf(enrollment);
                if (index >= 0) RemoveRedeliveryAt(index);
            }
        }

        private static void DispatchPublication(HostEnrollment host)
        {
            if (!host.TryClaimPublicationDispatch()) return;
            if (!host.IsCurrent())
            {
                EndHostForLostOwner(host);
                return;
            }
            try { host.OnAllAdmitted(host); }
            catch (Exception exception)
            {
                // After the owner announced H2 the outcome is durable; only an
                // unpublished enrollment fails here.
                if (host.State == HostState.Admitted)
                    FailHost(host, "H2 publication callback failed safely: " +
                        exception.GetType().Name,
                        NativeBootstrapEnrollmentRefusal.PublicationFailed);
            }
        }

        // --------------------------------------------------------------- entrant

        internal static bool TryBeginEntrant(EntrantRequest request, double now,
            out EntrantEnrollment enrollment, out string error)
        {
            enrollment = null;
            error = "the native bootstrap entrant enrollment request is invalid";
            if (request == null || !IsDefinedPurpose(request.Purpose) ||
                request.Attempt == null || request.LocalSteamId == 0UL ||
                request.LocalSteamId == request.Attempt.HostSteamId ||
                !request.Attempt.Contains(request.LocalSteamId) ||
                request.IsOwnerCurrent == null || request.Transport == null ||
                request.Produce == null || request.OnPublished == null ||
                request.OnFailure == null)
                return false;
            var created = new EntrantEnrollment(request, now);
            lock (Gate)
            {
                if (activeEntrant != null && activeEntrant.State != EntrantState.Failed &&
                    activeEntrant.State != EntrantState.Retired)
                {
                    error = "another native bootstrap entrant enrollment is still active";
                    return false;
                }
                activeEntrant = created;
            }
            if (!created.IsCurrent())
            {
                RetireEntrant(created);
                error = "the entrant enrollment owner changed before the prepare request";
                return false;
            }
            enrollment = created;
            error = string.Empty;
            return true;
        }

        internal static void FailEntrant(EntrantEnrollment enrollment, string reason,
            NativeBootstrapEnrollmentRefusal? refusal)
        {
            if (enrollment == null) return;
            bool notify;
            lock (Gate)
            {
                notify = enrollment.State != EntrantState.Failed &&
                    enrollment.State != EntrantState.Retired;
                if (notify)
                {
                    enrollment.State = EntrantState.Failed;
                    enrollment.FailureReason = reason;
                }
                if (ReferenceEquals(activeEntrant, enrollment)) activeEntrant = null;
            }
            if (!notify) return;
            if (refusal.HasValue && enrollment.RequestId != Guid.Empty &&
                enrollment.BootstrapId != Guid.Empty && enrollment.H1Reference != null &&
                enrollment.CanSendToHost())
                SendEntrantRefusal(enrollment, refusal.Value);
            try { enrollment.OnFailure?.Invoke(enrollment, reason); }
            catch (Exception) { }
        }

        internal static void RetireEntrant(EntrantEnrollment enrollment)
        {
            if (enrollment == null) return;
            lock (Gate)
            {
                if (enrollment.State != EntrantState.Failed)
                    enrollment.State = EntrantState.Retired;
                if (ReferenceEquals(activeEntrant, enrollment)) activeEntrant = null;
            }
        }

        private static void EndEntrantForLostOwner(EntrantEnrollment enrollment)
        {
            // Once published the host has nothing left to wait for; before
            // that it receives a terminal refusal.
            if (enrollment.State == EntrantState.Published)
                RetireEntrant(enrollment);
            else
                FailEntrant(enrollment, "the entrant enrollment owner is no longer current",
                    NativeBootstrapEnrollmentRefusal.AttemptRetired);
        }

        internal static bool TryHandleEntrantPrepare(ulong sender,
            NativeBootstrapEnrollmentCodec.Frame frame, double now, out string error)
        {
            error = "the prepare request does not belong to an active entrant enrollment";
            EntrantEnrollment enrollment = ActiveEntrant;
            if (enrollment == null || frame == null ||
                frame.Kind != KindFor(enrollment.Purpose, NativeBootstrapEnrollmentKind.Prepare))
                return false;
            if (!enrollment.IsCurrent())
            {
                EndEntrantForLostOwner(enrollment);
                return false;
            }
            if (sender != enrollment.Attempt.HostSteamId ||
                !enrollment.Attempt.MatchesFrame(frame) ||
                frame.EntrantSteamId != enrollment.LocalSteamId ||
                !enrollment.Attempt.SameRoster(frame.CopyRoster()))
            {
                error = "the prepare request does not match the exact accepted attempt";
                return false;
            }

            if (enrollment.State == EntrantState.Published)
            {
                // H2 was already announced for this exact request; a later
                // prepare cannot change it and is not acted on.
                error = frame.RequestId == enrollment.RequestId ? string.Empty
                    : "a prepare arrived after the H2 notice";
                return frame.RequestId == enrollment.RequestId;
            }
            if (enrollment.State == EntrantState.ProfileSent)
            {
                // One host enrollment runs per exact attempt, so any change of
                // request, bootstrap, or H1 identity is a protocol violation.
                if (frame.RequestId != enrollment.RequestId ||
                    frame.BootstrapId != enrollment.BootstrapId ||
                    !frame.H1Reference.Equals(enrollment.H1Reference))
                {
                    FailEntrant(enrollment,
                        "the host changed the enrollment identity after the profile was sent",
                        NativeBootstrapEnrollmentRefusal.ProtocolViolation);
                    error = "conflicting prepare";
                    return false;
                }
                SendProfile(enrollment);
                error = string.Empty;
                return true;
            }
            if (enrollment.State == EntrantState.AwaitingReturningDecision)
            {
                if (frame.RequestId != enrollment.RequestId ||
                    frame.BootstrapId != enrollment.BootstrapId ||
                    !frame.H1Reference.Equals(enrollment.H1Reference))
                {
                    FailEntrant(enrollment,
                        "the host changed the enrollment identity while its returning claim was pending",
                        NativeBootstrapEnrollmentRefusal.ProtocolViolation);
                    error = "conflicting prepare";
                    return false;
                }
                SendClaim(enrollment);
                error = string.Empty;
                return true;
            }
            if (enrollment.State != EntrantState.AwaitingPrepare) return false;

            enrollment.RequestId = frame.RequestId;
            enrollment.BootstrapId = frame.BootstrapId;
            enrollment.H1Reference = frame.H1Reference;
            enrollment.SetPreparePosition(frame.X, frame.Y, frame.Z);
            if (enrollment.Purpose == NativeBootstrapEnrollmentPurpose.Newcomer)
            {
                enrollment.State = EntrantState.AwaitingReturningDecision;
                enrollment.Deadline = now + EntrantPublishDeadlineSeconds;
                SendClaim(enrollment);
                error = string.Empty;
                return true;
            }

            return ProduceAndSendProfile(enrollment, now, out error);
        }

        private static bool ProduceAndSendProfile(EntrantEnrollment enrollment,
            double now, out string error)
        {
            error = "the entrant fresh profile could not be produced";
            EntrantState producingState = enrollment?.State ?? EntrantState.Failed;
            if (producingState != EntrantState.AwaitingPrepare &&
                producingState != EntrantState.AwaitingReturningDecision)
                return false;
            byte[] body = null;
            NativeBootstrapEnrollmentRefusal refusalCode =
                NativeBootstrapEnrollmentRefusal.ProducerUnavailable;
            string refusal = "the entrant fresh profile could not be produced";
            bool produced;
            try
            {
                produced = enrollment.Produce(enrollment.LocalSteamId,
                    enrollment.PrepareX, enrollment.PrepareY, enrollment.PrepareZ,
                    out body, out refusalCode, out refusal);
            }
            catch (Exception exception)
            {
                produced = false;
                refusal = "entrant production failed safely: " + exception.GetType().Name;
            }
            if (!IsActiveEntrant(enrollment) || enrollment.State != producingState)
            {
                error = "the entrant enrollment changed during fresh-profile production";
                return false;
            }
            if (!enrollment.IsCurrent())
            {
                EndEntrantForLostOwner(enrollment);
                error = "the entrant enrollment owner changed during fresh-profile production";
                return false;
            }
            if (!produced || body == null || body.Length == 0 ||
                body.Length > NativeBootstrapEnrollmentCodec.MaximumProfileBodyBytes)
            {
                FailEntrant(enrollment, refusal, refusalCode);
                error = refusal;
                return false;
            }
            enrollment.SetBody(body);
            enrollment.State = EntrantState.ProfileSent;
            enrollment.Deadline = now + EntrantPublishDeadlineSeconds;
            SendProfile(enrollment);
            error = string.Empty;
            return true;
        }

        internal static bool TryHandleEntrantPublished(ulong sender,
            NativeBootstrapEnrollmentCodec.Frame frame, double now, out string error)
        {
            error = "the H2 notice does not belong to an active entrant enrollment";
            EntrantEnrollment enrollment = ActiveEntrant;
            if (enrollment == null || frame == null ||
                frame.Kind != KindFor(enrollment.Purpose, NativeBootstrapEnrollmentKind.Published))
                return false;
            if (!enrollment.IsCurrent())
            {
                EndEntrantForLostOwner(enrollment);
                return false;
            }
            if (sender != enrollment.Attempt.HostSteamId ||
                !enrollment.Attempt.MatchesFrame(frame) ||
                frame.EntrantSteamId != enrollment.LocalSteamId ||
                (enrollment.State != EntrantState.ProfileSent &&
                 enrollment.State != EntrantState.Published) ||
                frame.RequestId != enrollment.RequestId ||
                frame.BootstrapId != enrollment.BootstrapId ||
                !frame.H1Reference.Equals(enrollment.H1Reference))
            {
                error = "the H2 notice does not match this entrant's exact prepare";
                return false;
            }
            if (enrollment.State == EntrantState.Published)
            {
                if (enrollment.H2Reference.Equals(frame.H2Reference))
                {
                    error = string.Empty;
                    return true;
                }
                FailEntrant(enrollment, "the host announced a conflicting H2 reference",
                    NativeBootstrapEnrollmentRefusal.ProtocolViolation);
                error = "conflicting H2 notice";
                return false;
            }
            enrollment.H2Reference = frame.H2Reference;
            enrollment.State = EntrantState.Published;
            try { enrollment.OnPublished(enrollment); }
            catch (Exception exception)
            {
                FailEntrant(enrollment, "the H2 notice continuation failed safely: " +
                    exception.GetType().Name, NativeBootstrapEnrollmentRefusal.AttemptRetired);
                error = "published continuation failed";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool TryHandleEntrantDecision(ulong sender,
            NativeBootstrapEnrollmentCodec.Frame frame, double now, out string error)
        {
            error = "the returning decision does not belong to an active newcomer enrollment";
            EntrantEnrollment enrollment = ActiveEntrant;
            if (enrollment == null || frame == null ||
                frame.Kind != NativeBootstrapEnrollmentKind.NewcomerDecision ||
                enrollment.Purpose != NativeBootstrapEnrollmentPurpose.Newcomer)
                return false;
            if (!enrollment.IsCurrent())
            {
                EndEntrantForLostOwner(enrollment);
                return false;
            }
            if (!enrollment.Attempt.MatchesFrame(frame) ||
                sender != enrollment.Attempt.HostSteamId ||
                (enrollment.State != EntrantState.AwaitingReturningDecision &&
                 !(enrollment.State == EntrantState.ProfileSent &&
                   enrollment.HasVerifiedReturningDecision)) ||
                frame.RequestId != enrollment.RequestId ||
                frame.BootstrapId != enrollment.BootstrapId ||
                !frame.H1Reference.Equals(enrollment.H1Reference))
            {
                error = "the returning decision does not match the exact newcomer request";
                return false;
            }
            ReturningPeerClaimDisposition disposition = frame.Decision == 1
                ? ReturningPeerClaimDisposition.Current
                : frame.Decision == 2
                    ? ReturningPeerClaimDisposition.CarryForward
                    : frame.Decision == 4
                        ? ReturningPeerClaimDisposition.NoClaim
                        : ReturningPeerClaimDisposition.Refused;
            if (enrollment.HasVerifiedReturningDecision)
            {
                bool sameHead = (enrollment.ReturningDecidedHead == null &&
                        frame.DecidedHead == null) ||
                    (enrollment.ReturningDecidedHead != null &&
                        enrollment.ReturningDecidedHead.Equals(frame.DecidedHead));
                if (enrollment.ReturningClaimDisposition == disposition && sameHead)
                {
                    error = string.Empty;
                    return true;
                }
                FailEntrant(enrollment, "the host returned a conflicting returning decision",
                    NativeBootstrapEnrollmentRefusal.ProtocolViolation);
                error = "conflicting returning decision";
                return false;
            }
            ReturningPeerClaimVerification verification =
                ReturningPeerClaimExchange.VerifyClient(enrollment.CopyReturningClaim(), disposition,
                    frame.DecidedHead, enrollment.H1Reference);
            enrollment.SetReturningClaimVerification(verification, disposition,
                frame.DecidedHead);
            if (verification != ReturningPeerClaimVerification.NoClaim &&
                verification != ReturningPeerClaimVerification.Accepted &&
                verification != ReturningPeerClaimVerification.Refused)
            {
                FailEntrant(enrollment,
                    "the host returning decision did not verify: " + verification,
                    NativeBootstrapEnrollmentRefusal.ProtocolViolation);
                error = "the host returning decision did not verify";
                return false;
            }
            try
            {
                if (enrollment.OnReturningDecisionVerified == null)
                    ContinueAfterVerifiedReturningDecision(enrollment, now);
                else
                    enrollment.OnReturningDecisionVerified(enrollment, now);
            }
            catch (Exception exception)
            {
                FailEntrant(enrollment,
                    "the returning-decision continuation failed safely: " +
                    exception.GetType().Name,
                    NativeBootstrapEnrollmentRefusal.ProfileRejected);
                error = "returning-decision continuation failed";
                return false;
            }
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Fresh enrollment is only for a host-confirmed no-claim newcomer.
        /// A valid returning claim cannot be replaced with fresh state while
        /// the ordinary returning-character transfer route is unavailable.
        /// </summary>
        internal static void ContinueAfterVerifiedReturningDecision(
            EntrantEnrollment enrollment, double now)
        {
            if (enrollment == null || enrollment.Purpose !=
                    NativeBootstrapEnrollmentPurpose.Newcomer ||
                enrollment.State != EntrantState.AwaitingReturningDecision)
                return;
            if (enrollment.ReturningClaimVerification == ReturningPeerClaimVerification.NoClaim &&
                enrollment.ReturningClaimDisposition == ReturningPeerClaimDisposition.NoClaim)
            {
                ProduceAndSendProfile(enrollment, now, out _);
                return;
            }
            string reason = enrollment.ReturningClaimVerification ==
                ReturningPeerClaimVerification.Accepted
                    ? "the returning character was verified, but its ordinary transfer route is not available during newcomer enrollment"
                    : "the host refused the returning claim; a fresh character was not published";
            FailEntrant(enrollment, reason,
                NativeBootstrapEnrollmentRefusal.ProfileRejected);
        }

        private static bool TryHandleEntrantRefusal(ulong sender,
            NativeBootstrapEnrollmentCodec.Frame frame)
        {
            EntrantEnrollment enrollment = ActiveEntrant;
            if (enrollment == null || frame == null ||
                frame.Kind != KindFor(enrollment.Purpose, NativeBootstrapEnrollmentKind.Refusal))
                return false;
            if (!enrollment.IsCurrent())
            {
                EndEntrantForLostOwner(enrollment);
                return false;
            }
            // A published entrant ignores host refusals: H2 is durable and its
            // checkpoint acquisition carries its own session fences.
            if (enrollment.State == EntrantState.Published ||
                sender != enrollment.Attempt.HostSteamId ||
                !enrollment.Attempt.MatchesFrame(frame) ||
                frame.EntrantSteamId != enrollment.LocalSteamId)
                return false;
            // Before any prepare there is no request identity to compare; the
            // exact attempt tuple and host sender are then the binding. One
            // host enrollment runs per attempt, so no earlier enrollment of
            // this attempt can have left a stale refusal behind.
            if (enrollment.State != EntrantState.AwaitingPrepare &&
                (frame.RequestId != enrollment.RequestId ||
                 frame.BootstrapId != enrollment.BootstrapId ||
                 !frame.H1Reference.Equals(enrollment.H1Reference)))
                return false;
            enrollment.HostRefusal = frame.Refusal;
            FailEntrant(enrollment, "the host ended " + PurposeText(enrollment.Purpose) +
                " enrollment: " + frame.Refusal, null);
            return true;
        }

        // ---------------------------------------------------------------- shared

        /// <summary>
        /// Cheap pre-decode filter for the receive boundary: true only when an
        /// active enrollment of the local role could act on a frame of this
        /// kind from this sender. Frames that fail it are dropped before the
        /// body is copied or hashed.
        /// </summary>
        internal static bool IsExpectedFrame(bool localIsHost, ulong sender,
            NativeBootstrapEnrollmentKind kind, ulong frameEntrantSteamId,
            Guid frameRequestId)
        {
            if (sender == 0UL) return false;
            lock (Gate)
            {
                if (localIsHost)
                {
                    if (frameEntrantSteamId != sender)
                        return false;
                    NativeBootstrapEnrollmentKind shape =
                        NativeBootstrapEnrollmentCodec.ShapeOf(kind);
                    if (shape == NativeBootstrapEnrollmentKind.Refusal)
                    {
                        HostEnrollment host = activeHost;
                        if (host != null && MatchesPurpose(host.Purpose, kind) &&
                            host.TryGetSlot(sender, out EntrantSlot activeSlot) &&
                            (host.State == HostState.Preparing || host.State == HostState.Admitted ||
                             host.State == HostState.Published) &&
                            activeSlot.RequestId == frameRequestId &&
                            !activeSlot.RefusedAfterAdmission.HasValue)
                            return true;
                        return IsExpectedHeldRefusalLocked(sender, kind, frameEntrantSteamId,
                            frameRequestId);
                    }

                    HostEnrollment active = activeHost;
                    if (active == null || !MatchesPurpose(active.Purpose, kind) ||
                        !active.TryGetSlot(sender, out EntrantSlot slot))
                        return false;
                    switch (shape)
                    {
                        case NativeBootstrapEnrollmentKind.Profile:
                            // Only bounded frames reach a decode without
                            // their exact request identity.
                            return active.State == HostState.Preparing &&
                                slot.Admission == null && frameRequestId == slot.RequestId &&
                                (active.Purpose != NativeBootstrapEnrollmentPurpose.Newcomer ||
                                    slot.ReturningDecision?.Disposition ==
                                        ReturningPeerClaimDisposition.NoClaim);
                        case NativeBootstrapEnrollmentKind.NewcomerClaim:
                            return active.Purpose == NativeBootstrapEnrollmentPurpose.Newcomer &&
                                (active.State == HostState.Preparing ||
                                 active.State == HostState.Admitted) &&
                                frameRequestId == slot.RequestId;
                        default:
                            return false;
                    }
                }

                EntrantEnrollment entrant = activeEntrant;
                if (entrant == null || sender != entrant.Attempt.HostSteamId ||
                    frameEntrantSteamId != entrant.LocalSteamId ||
                    !MatchesPurpose(entrant.Purpose, kind))
                    return false;
                switch (NativeBootstrapEnrollmentCodec.ShapeOf(kind))
                {
                    case NativeBootstrapEnrollmentKind.Prepare:
                        return entrant.State == EntrantState.AwaitingPrepare ||
                            entrant.State == EntrantState.AwaitingReturningDecision ||
                            entrant.State == EntrantState.ProfileSent ||
                            entrant.State == EntrantState.Published;
                    case NativeBootstrapEnrollmentKind.Published:
                        return entrant.State == EntrantState.ProfileSent ||
                            entrant.State == EntrantState.Published;
                    case NativeBootstrapEnrollmentKind.Refusal:
                        return entrant.State == EntrantState.AwaitingPrepare ||
                            ((entrant.State == EntrantState.AwaitingReturningDecision ||
                              entrant.State == EntrantState.ProfileSent) &&
                             frameRequestId == entrant.RequestId);
                    case NativeBootstrapEnrollmentKind.NewcomerDecision:
                        return entrant.Purpose == NativeBootstrapEnrollmentPurpose.Newcomer &&
                            (entrant.State == EntrantState.AwaitingReturningDecision ||
                             (entrant.State == EntrantState.ProfileSent &&
                              entrant.HasVerifiedReturningDecision));
                    default:
                        return false;
                }
            }
        }

        /// <summary>Why the receive gate refused a frame as undecodable.</summary>
        internal enum UndecodableFrameKind
        {
            /// <summary>The fixed header or the exact length its kind implies was wrong.</summary>
            MalformedHeader,
            /// <summary>The full decode failed, for example on the profile digest.</summary>
            FailedDecode
        }

        /// <summary>
        /// A callback-free snapshot of the one enrollment that could be charged
        /// for a malformed receive. The receive gate captures this before asking
        /// lobby-role predicates, which may synchronously replace the enrollment.
        /// </summary>
        internal sealed class UndecodableFrameTarget
        {
            internal bool LocalIsHost { get; }
            internal ulong Sender { get; }
            internal ulong LobbyId { get; }
            internal ulong SessionHostSteamId { get; }
            internal ulong SessionEpoch { get; }
            internal ulong LocalActorSteamId { get; }
            internal HostEnrollment Host { get; }
            internal EntrantEnrollment Entrant { get; }

            internal UndecodableFrameTarget(bool localIsHost, ulong sender, ulong lobbyId,
                ulong sessionHostSteamId, ulong sessionEpoch, ulong localActorSteamId,
                HostEnrollment host, EntrantEnrollment entrant)
            {
                LocalIsHost = localIsHost;
                Sender = sender;
                LobbyId = lobbyId;
                SessionHostSteamId = sessionHostSteamId;
                SessionEpoch = sessionEpoch;
                LocalActorSteamId = localActorSteamId;
                Host = host;
                Entrant = entrant;
            }
        }

        /// <summary>
        /// Captures the exact active enrollment a malformed receive may charge,
        /// before the receive gate invokes callback-capable lobby predicates.
        /// The immutable session tuple must match the enrollment itself.
        /// </summary>
        internal static bool TryCaptureUndecodableFrameTarget(bool localIsHost,
            ulong sender, ulong lobbyId, ulong sessionHostSteamId, ulong sessionEpoch,
            ulong localActorSteamId, out UndecodableFrameTarget target)
        {
            target = null;
            if (sender == 0UL || lobbyId == 0UL || sessionHostSteamId == 0UL ||
                sessionEpoch == 0UL || localActorSteamId == 0UL) return false;
            lock (Gate)
            {
                if (localIsHost)
                {
                    HostEnrollment active = activeHost;
                    if (active == null || active.State != HostState.Preparing ||
                        sender == sessionHostSteamId ||
                        active.Attempt.LobbyId != lobbyId ||
                        active.Attempt.HostSteamId != sessionHostSteamId ||
                        active.Attempt.SessionEpoch != sessionEpoch ||
                        localActorSteamId != sessionHostSteamId ||
                        !active.TryGetSlot(sender, out _)) return false;
                    target = new UndecodableFrameTarget(true, sender, lobbyId,
                        sessionHostSteamId, sessionEpoch, localActorSteamId, active, null);
                    return true;
                }

                EntrantEnrollment entrant = activeEntrant;
                if (entrant == null || sender != sessionHostSteamId ||
                    entrant.Attempt.LobbyId != lobbyId ||
                    entrant.Attempt.HostSteamId != sessionHostSteamId ||
                    entrant.Attempt.SessionEpoch != sessionEpoch ||
                    entrant.LocalSteamId != localActorSteamId ||
                (entrant.State != EntrantState.AwaitingPrepare &&
                 entrant.State != EntrantState.AwaitingReturningDecision &&
                     entrant.State != EntrantState.ProfileSent)) return false;
                target = new UndecodableFrameTarget(false, sender, lobbyId,
                    sessionHostSteamId, sessionEpoch, localActorSteamId, null, entrant);
                return true;
            }
        }

        /// <summary>
        /// Spends one frame of the captured enrollment's
        /// <see cref="UndecodableFrameBudget"/> for a frame the receive gate
        /// refused as malformed or undecodable. Only the peer this side
        /// exchanges with is charged, and only while the enrollment can still
        /// fail visibly: a host from the entrants of its own roster while it
        /// is preparing them, an entrant from its host before it is
        /// published. A published or retired enrollment, and a sender it does
        /// not exchange with, are never charged, so a later noise frame can
        /// neither retire a published notice nor end an unrelated exchange.
        /// The frame that exceeds the budget ends the enrollment through the
        /// ordinary failure path (a terminal protocol-violation refusal and the
        /// owner's failure callback) with a reason that names the budget.
        /// Returns true when the frame was charged.
        /// </summary>
        internal static bool TrySpendUndecodableFrame(UndecodableFrameTarget target,
            UndecodableFrameKind kind, Func<bool> isSessionCurrent)
        {
            if (target == null) return false;
            ulong sender = target.Sender;
            HostEnrollment host = null;
            EntrantEnrollment entrant = null;
            string failureReason = null;
            lock (Gate)
            {
                if (!IsCapturedSessionCurrent(isSessionCurrent)) return false;
                if (target.LocalIsHost)
                {
                    HostEnrollment active = activeHost;
                    if (active == null || !ReferenceEquals(active, target.Host) ||
                        active.State != HostState.Preparing ||
                        active.Attempt.LobbyId != target.LobbyId ||
                        active.Attempt.HostSteamId != target.SessionHostSteamId ||
                        active.Attempt.SessionEpoch != target.SessionEpoch ||
                        target.LocalActorSteamId != target.SessionHostSteamId ||
                        !active.TryGetSlot(sender, out _))
                        return false;
                    if (active.SpendUndecodableFrame() <= UndecodableFrameBudget)
                        return true;
                    host = active;
                    string latest = kind == UndecodableFrameKind.MalformedHeader
                        ? "malformed" : "undecodable";
                    failureReason = "entrant " + sender + " sent more than " +
                        UndecodableFrameBudget + " malformed or undecodable opcode-127 frames " +
                        "during " + PurposeText(host.Purpose) + " enrollment (the latest was " +
                        latest + ")";
                    host.State = HostState.Failed;
                    host.FailureReason = failureReason;
                    if (ReferenceEquals(activeHost, host)) activeHost = null;
                }
                else
                {
                    EntrantEnrollment active = activeEntrant;
                    if (active == null || !ReferenceEquals(active, target.Entrant) ||
                        sender != active.Attempt.HostSteamId ||
                        active.Attempt.LobbyId != target.LobbyId ||
                        active.Attempt.HostSteamId != target.SessionHostSteamId ||
                        active.Attempt.SessionEpoch != target.SessionEpoch ||
                        active.LocalSteamId != target.LocalActorSteamId ||
                        (active.State != EntrantState.AwaitingPrepare &&
                         active.State != EntrantState.AwaitingReturningDecision &&
                         active.State != EntrantState.ProfileSent))
                        return false;
                    if (active.SpendUndecodableFrame() <= UndecodableFrameBudget)
                        return true;
                    entrant = active;
                    string latest = kind == UndecodableFrameKind.MalformedHeader
                        ? "malformed" : "undecodable";
                    failureReason = "the host sent more than " + UndecodableFrameBudget +
                        " malformed or undecodable opcode-127 frames during " +
                        PurposeText(entrant.Purpose) + " enrollment (the latest was " + latest + ")";
                    entrant.State = EntrantState.Failed;
                    entrant.FailureReason = failureReason;
                    if (ReferenceEquals(activeEntrant, entrant)) activeEntrant = null;
                }
            }

            if (host != null)
            {
                foreach (KeyValuePair<ulong, EntrantSlot> slot in host.Slots)
                    SendHostRefusal(host, slot.Key, slot.Value,
                        NativeBootstrapEnrollmentRefusal.ProtocolViolation);
                try { host.OnFailure?.Invoke(host, failureReason); }
                catch (Exception) { }
            }
            else
            {
                if (entrant.RequestId != Guid.Empty && entrant.BootstrapId != Guid.Empty &&
                    entrant.H1Reference != null && entrant.CanSendToHost())
                    SendEntrantRefusal(entrant, NativeBootstrapEnrollmentRefusal.ProtocolViolation);
                try { entrant.OnFailure?.Invoke(entrant, failureReason); }
                catch (Exception) { }
            }
            return true;
        }

        private static bool IsCapturedSessionCurrent(Func<bool> isSessionCurrent)
        {
            if (isSessionCurrent == null) return true;
            try { return isSessionCurrent(); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Routes one decoded, session-bound frame. The caller has already
        /// checked the lobby/session tuple and the sender's lobby role.
        /// </summary>
        internal static bool HandleFrame(ulong sender,
            NativeBootstrapEnrollmentCodec.Frame frame, bool localIsHost, double now)
        {
            if (frame == null || sender == 0UL) return false;
            if (localIsHost)
            {
                switch (NativeBootstrapEnrollmentCodec.ShapeOf(frame.Kind))
                {
                    case NativeBootstrapEnrollmentKind.Profile:
                        return TryHandleHostProfile(sender, frame, now, out _);
                    case NativeBootstrapEnrollmentKind.Refusal:
                        return TryHandleHostRefusal(sender, frame);
                    case NativeBootstrapEnrollmentKind.NewcomerClaim:
                        return TryHandleHostClaim(sender, frame, now, out _);
                    default:
                        return false;
                }
            }
            switch (NativeBootstrapEnrollmentCodec.ShapeOf(frame.Kind))
            {
                case NativeBootstrapEnrollmentKind.Prepare:
                    return TryHandleEntrantPrepare(sender, frame, now, out _);
                case NativeBootstrapEnrollmentKind.Published:
                    return TryHandleEntrantPublished(sender, frame, now, out _);
                case NativeBootstrapEnrollmentKind.Refusal:
                    return TryHandleEntrantRefusal(sender, frame);
                case NativeBootstrapEnrollmentKind.NewcomerDecision:
                    return TryHandleEntrantDecision(sender, frame, now, out _);
                default:
                    return false;
            }
        }

        internal const double PumpIntervalSeconds = 0.5;
        private static double lastPumpEvaluation = double.NegativeInfinity;

        /// <summary>
        /// Main-thread resend, deadline, and publication pump for both roles.
        /// Owner currency can be costly, so the pump evaluates at most every
        /// half second, except that a pending H2 publication dispatches at
        /// once.
        /// </summary>
        internal static void Pump(double now)
        {
            lock (Gate)
            {
                if (activeHost == null && activeEntrant == null && redeliveries.Count == 0)
                    return;
                bool publicationPending = activeHost != null &&
                    activeHost.IsPublicationDispatchPending;
                if (!publicationPending && now >= lastPumpEvaluation &&
                    now - lastPumpEvaluation < PumpIntervalSeconds)
                    return;
                lastPumpEvaluation = now;
            }
            PumpNow(now);
        }

        private static void PumpNow(double now)
        {
            PumpRedeliveries(now);
            HostEnrollment host = ActiveHost;
            if (host != null)
            {
                if (!host.IsCurrent())
                {
                    EndHostForLostOwner(host);
                }
                else if (host.State == HostState.Preparing)
                {
                    if (now > host.Deadline)
                    {
                        FailHost(host, "timed out waiting for entrant fresh profiles");
                    }
                    else
                    {
                        foreach (KeyValuePair<ulong, EntrantSlot> slot in host.Slots)
                            if (slot.Value.Admission == null &&
                                now - slot.Value.LastSent >= PrepareResendSeconds)
                                SendPrepare(host, slot.Key, slot.Value, now);
                    }
                }
                else if (host.State == HostState.Admitted)
                {
                    if (host.IsPublicationDispatchPending)
                        DispatchPublication(host);
                    else if (now > host.PublicationDeadline &&
                        host.State == HostState.Admitted)
                        FailHost(host, "the H2 owner did not publish within its deadline",
                            NativeBootstrapEnrollmentRefusal.PublicationFailed);
                }
                else if (host.State == HostState.Published &&
                    now - host.PublishedAt <= HostPublishedAnnouncementSeconds)
                {
                    foreach (KeyValuePair<ulong, EntrantSlot> slot in host.Slots)
                        if (!slot.Value.PublishedAcknowledged &&
                            !slot.Value.RefusedAfterAdmission.HasValue &&
                            now - slot.Value.LastPublishedSent >= PublishedResendSeconds)
                            SendPublished(host, slot.Key, slot.Value, now);
                }
            }

            EntrantEnrollment entrant = ActiveEntrant;
            if (entrant != null)
            {
                if (!entrant.IsCurrent())
                    EndEntrantForLostOwner(entrant);
                else if (entrant.State != EntrantState.Published && now > entrant.Deadline)
                    FailEntrant(entrant, entrant.State == EntrantState.AwaitingPrepare
                        ? "timed out waiting for the host's " + PurposeText(entrant.Purpose) +
                            " prepare request"
                        : entrant.State == EntrantState.AwaitingReturningDecision
                            ? "timed out waiting for the host's returning-claim decision"
                            : "timed out waiting for the host's " + PublishedText(entrant.Purpose) +
                                " publication notice",
                        entrant.State == EntrantState.AwaitingPrepare
                            ? (NativeBootstrapEnrollmentRefusal?)null
                            : NativeBootstrapEnrollmentRefusal.AttemptRetired);
            }
        }

        /// <summary>
        /// Retires both roles silently, for session teardown or tests. Owners
        /// observe the teardown through their own session fences.
        /// </summary>
        internal static void ResetForSessionTeardown()
        {
            HostEnrollment host;
            EntrantEnrollment entrant;
            lock (Gate)
            {
                host = activeHost;
                entrant = activeEntrant;
                foreach (HostEnrollment held in redeliveries)
                    if (held.State != HostState.Failed) held.State = HostState.Retired;
                redeliveries.Clear();
                activeHost = null;
                activeEntrant = null;
                lastHostAttempt = null;
                lastPumpEvaluation = double.NegativeInfinity;
            }
            if (host != null && host.State != HostState.Failed) host.State = HostState.Retired;
            if (entrant != null && entrant.State != EntrantState.Failed)
                entrant.State = EntrantState.Retired;
        }

        private static void SendPrepare(HostEnrollment enrollment, ulong entrant,
            EntrantSlot slot, double now)
        {
            NativeBootstrapEnrollmentAttempt attempt = enrollment.Attempt;
            NativeBootstrapEnrollmentCodec.Frame frame;
            bool created = enrollment.Purpose == NativeBootstrapEnrollmentPurpose.Newcomer
                ? NativeBootstrapEnrollmentCodec.Frame.TryCreateNewcomerPrepare(slot.RequestId,
                    attempt.LobbyId, attempt.HostSteamId, attempt.SessionEpoch,
                    attempt.WorldGenerationId, attempt.LoadId, entrant,
                    enrollment.BootstrapId, enrollment.H1Reference, attempt.CopyRoster(),
                    enrollment.X, enrollment.Y, enrollment.Z, out frame)
                : NativeBootstrapEnrollmentCodec.Frame.TryCreatePrepare(slot.RequestId,
                    attempt.LobbyId, attempt.HostSteamId, attempt.SessionEpoch,
                    attempt.WorldGenerationId, attempt.LoadId, entrant,
                    enrollment.BootstrapId, enrollment.H1Reference, attempt.CopyRoster(),
                    enrollment.X, enrollment.Y, enrollment.Z, out frame);
            if (!created ||
                !NativeBootstrapEnrollmentCodec.TryEncode(frame, out byte[] bytes))
                return;
            slot.LastSent = now;
            if (!enrollment.CanSendTo(entrant)) return;
            SendGuarded(enrollment.Transport, entrant, bytes,
                () => IsActiveHost(enrollment) && enrollment.IsCurrent());
        }

        private static void SendPublished(HostEnrollment enrollment, ulong entrant,
            EntrantSlot slot, double now)
        {
            NativeBootstrapEnrollmentAttempt attempt = enrollment.Attempt;
            NativeBootstrapEnrollmentCodec.Frame frame;
            bool created = enrollment.Purpose == NativeBootstrapEnrollmentPurpose.Newcomer
                ? NativeBootstrapEnrollmentCodec.Frame.TryCreateNewcomerPublished(slot.RequestId,
                    attempt.LobbyId, attempt.HostSteamId, attempt.SessionEpoch,
                    attempt.WorldGenerationId, attempt.LoadId, entrant,
                    enrollment.BootstrapId, enrollment.H1Reference,
                    enrollment.H2Reference, out frame)
                : NativeBootstrapEnrollmentCodec.Frame.TryCreatePublished(slot.RequestId,
                    attempt.LobbyId, attempt.HostSteamId, attempt.SessionEpoch,
                    attempt.WorldGenerationId, attempt.LoadId, entrant,
                    enrollment.BootstrapId, enrollment.H1Reference,
                    enrollment.H2Reference, out frame);
            if (!created ||
                !NativeBootstrapEnrollmentCodec.TryEncode(frame, out byte[] bytes))
                return;
            slot.LastPublishedSent = now;
            slot.PublishedSends++;
            if (!enrollment.CanSendTo(entrant)) return;
            SendGuarded(enrollment.Transport, entrant, bytes,
                () => IsPublishedHostHeld(enrollment) && enrollment.IsCurrent());
        }

        private static void SendReturningDecision(HostEnrollment enrollment,
            ulong entrant, EntrantSlot slot, double now)
        {
            ReturningPeerClaimExchangeDecision outcome = slot.ReturningDecision;
            if (outcome == null) return;
            byte decision = outcome.Disposition == ReturningPeerClaimDisposition.NoClaim
                ? (byte)4
                : outcome.Disposition == ReturningPeerClaimDisposition.Current
                    ? (byte)1
                    : outcome.Disposition == ReturningPeerClaimDisposition.CarryForward
                        ? (byte)2
                        : (byte)3;
            CampaignRevisionReference decidedHead = decision >= 3
                ? null : outcome.DecidedHead;
            if (!NativeBootstrapEnrollmentCodec.Frame.TryCreateNewcomerDecision(
                    slot.RequestId, enrollment.Attempt.LobbyId,
                    enrollment.Attempt.HostSteamId, enrollment.Attempt.SessionEpoch,
                    enrollment.Attempt.WorldGenerationId, enrollment.Attempt.LoadId,
                    entrant, enrollment.BootstrapId, enrollment.H1Reference,
                    decision, decidedHead,
                    out NativeBootstrapEnrollmentCodec.Frame frame) ||
                !NativeBootstrapEnrollmentCodec.TryEncode(frame, out byte[] bytes))
                return;
            if (!enrollment.CanSendTo(entrant)) return;
            SendGuarded(enrollment.Transport, entrant, bytes,
                () => IsActiveHost(enrollment) && enrollment.IsCurrent());
        }

        private static void SendHostRefusal(HostEnrollment enrollment, ulong entrant,
            EntrantSlot slot, NativeBootstrapEnrollmentRefusal refusal)
        {
            NativeBootstrapEnrollmentAttempt attempt = enrollment.Attempt;
            if (!TryCreateRefusalFrame(enrollment.Purpose, slot.RequestId, attempt, entrant,
                    enrollment.BootstrapId, enrollment.H1Reference, refusal,
                    out NativeBootstrapEnrollmentCodec.Frame frame) ||
                !NativeBootstrapEnrollmentCodec.TryEncode(frame, out byte[] bytes))
                return;
            // A terminal notice is best effort and is not fenced by the now
            // failed enrollment; the frame still carries the exact tuple. A
            // departed peer is sent nothing.
            if (!enrollment.CanSendTo(entrant)) return;
            SendGuarded(enrollment.Transport, entrant, bytes, () => true);
        }

        private static void SendProfile(EntrantEnrollment enrollment)
        {
            NativeBootstrapEnrollmentAttempt attempt = enrollment.Attempt;
            byte[] body = enrollment.CopyBody();
            NativeBootstrapEnrollmentCodec.Frame frame = null;
            bool created = body != null &&
                (enrollment.Purpose == NativeBootstrapEnrollmentPurpose.Newcomer
                    ? NativeBootstrapEnrollmentCodec.Frame.TryCreateNewcomerProfile(
                        enrollment.RequestId, attempt.LobbyId, attempt.HostSteamId,
                        attempt.SessionEpoch, attempt.WorldGenerationId, attempt.LoadId,
                        enrollment.LocalSteamId, enrollment.BootstrapId,
                        enrollment.H1Reference, body, out frame)
                    : NativeBootstrapEnrollmentCodec.Frame.TryCreateProfile(
                        enrollment.RequestId, attempt.LobbyId, attempt.HostSteamId,
                        attempt.SessionEpoch, attempt.WorldGenerationId, attempt.LoadId,
                        enrollment.LocalSteamId, enrollment.BootstrapId,
                        enrollment.H1Reference, body, out frame));
            if (!created ||
                !NativeBootstrapEnrollmentCodec.TryEncode(frame, out byte[] bytes))
                return;
            SendGuarded(enrollment.Transport, attempt.HostSteamId, bytes,
                () => IsActiveEntrant(enrollment) && enrollment.IsCurrent() &&
                    enrollment.CanSendToHost());
        }

        private static void SendClaim(EntrantEnrollment enrollment)
        {
            NativeBootstrapEnrollmentAttempt attempt = enrollment.Attempt;
            byte[] claim = enrollment.Purpose == NativeBootstrapEnrollmentPurpose.Newcomer
                ? enrollment.CopyReturningClaim() : null;
            if (enrollment.Purpose == NativeBootstrapEnrollmentPurpose.Newcomer &&
                NativeBootstrapEnrollmentCodec.Frame.TryCreateNewcomerClaim(
                    enrollment.RequestId, attempt.LobbyId, attempt.HostSteamId,
                    attempt.SessionEpoch, attempt.WorldGenerationId, attempt.LoadId,
                    enrollment.LocalSteamId, enrollment.BootstrapId,
                    enrollment.H1Reference, claim,
                    out NativeBootstrapEnrollmentCodec.Frame claimFrame) &&
                NativeBootstrapEnrollmentCodec.TryEncode(claimFrame, out byte[] claimBytes))
            {
                SendGuarded(enrollment.Transport, attempt.HostSteamId, claimBytes,
                    () => IsActiveEntrant(enrollment) && enrollment.IsCurrent() &&
                        enrollment.CanSendToHost());
            }
        }

        private static void SendEntrantRefusal(EntrantEnrollment enrollment,
            NativeBootstrapEnrollmentRefusal refusal)
        {
            NativeBootstrapEnrollmentAttempt attempt = enrollment.Attempt;
            if (!TryCreateRefusalFrame(enrollment.Purpose, enrollment.RequestId, attempt,
                    enrollment.LocalSteamId, enrollment.BootstrapId, enrollment.H1Reference,
                    refusal, out NativeBootstrapEnrollmentCodec.Frame frame) ||
                !NativeBootstrapEnrollmentCodec.TryEncode(frame, out byte[] bytes))
                return;
            SendGuarded(enrollment.Transport, attempt.HostSteamId, bytes,
                enrollment.CanSendToHost);
        }

        private static void SendGuarded(INativeBootstrapEnrollmentTransport transport,
            ulong recipient, byte[] bytes, Func<bool> stillCurrent)
        {
            try { transport?.TrySendEnrollment(recipient, bytes, stillCurrent); }
            catch (Exception) { }
        }

        private static bool TryCreateRefusalFrame(NativeBootstrapEnrollmentPurpose purpose,
            Guid requestId, NativeBootstrapEnrollmentAttempt attempt, ulong entrant,
            Guid enrollmentId, CampaignRevisionReference baseReference,
            NativeBootstrapEnrollmentRefusal refusal,
            out NativeBootstrapEnrollmentCodec.Frame frame) =>
            purpose == NativeBootstrapEnrollmentPurpose.Newcomer
                ? NativeBootstrapEnrollmentCodec.Frame.TryCreateNewcomerRefusal(requestId,
                    attempt.LobbyId, attempt.HostSteamId, attempt.SessionEpoch,
                    attempt.WorldGenerationId, attempt.LoadId, entrant, enrollmentId,
                    baseReference, refusal, out frame)
                : NativeBootstrapEnrollmentCodec.Frame.TryCreateRefusal(requestId,
                    attempt.LobbyId, attempt.HostSteamId, attempt.SessionEpoch,
                    attempt.WorldGenerationId, attempt.LoadId, entrant, enrollmentId,
                    baseReference, refusal, out frame);

        /// <summary>The exact frame kind of <paramref name="shape"/> for a purpose.</summary>
        internal static NativeBootstrapEnrollmentKind KindFor(
            NativeBootstrapEnrollmentPurpose purpose, NativeBootstrapEnrollmentKind shape) =>
            purpose == NativeBootstrapEnrollmentPurpose.Newcomer
                ? (NativeBootstrapEnrollmentKind)((byte)shape + 4)
                : shape;

        private static bool MatchesPurpose(NativeBootstrapEnrollmentPurpose purpose,
            NativeBootstrapEnrollmentKind kind) =>
            NativeBootstrapEnrollmentCodec.IsNewcomerKind(kind) ==
                (purpose == NativeBootstrapEnrollmentPurpose.Newcomer);

        /// <summary>
        /// A bootstrap base is the revision-1 H1; a newcomer base is a playable
        /// campaign head, revision 2 or later, that still has a next revision.
        /// </summary>
        private static bool IsValidBase(NativeBootstrapEnrollmentPurpose purpose,
            CampaignRevisionReference baseReference) =>
            baseReference != null &&
            (purpose == NativeBootstrapEnrollmentPurpose.Bootstrap
                ? baseReference.Revision == 1UL
                : purpose == NativeBootstrapEnrollmentPurpose.Newcomer &&
                    baseReference.Revision >= 2UL &&
                    baseReference.Revision != ulong.MaxValue);

        /// <summary>
        /// A bootstrap enrollment lists no entrants (it takes every non-host
        /// roster member) and freezes nothing. A newcomer enrollment's list is
        /// copied exactly once, and the copy must name one to three distinct
        /// non-host members of the attempt's frozen roster; the slots are built
        /// from that copy, so a caller's later change to its list has no effect.
        /// </summary>
        private static bool TryFreezeEntrants(HostRequest request, out ulong[] frozen)
        {
            frozen = null;
            if (request.Purpose == NativeBootstrapEnrollmentPurpose.Bootstrap)
                return request.Entrants == null;
            if (request.Purpose != NativeBootstrapEnrollmentPurpose.Newcomer ||
                request.Entrants == null)
                return false;
            ulong[] copy;
            try
            {
                int count = request.Entrants.Count;
                if (count < 1 || count >= request.Attempt.RosterCount) return false;
                copy = new ulong[count];
                for (int i = 0; i < count; i++) copy[i] = request.Entrants[i];
            }
            catch (Exception) { return false; }
            var seen = new HashSet<ulong>();
            foreach (ulong newcomer in copy)
                if (newcomer == 0UL || newcomer == request.Attempt.HostSteamId ||
                    !request.Attempt.Contains(newcomer) || !seen.Add(newcomer))
                    return false;
            frozen = copy;
            return true;
        }

        private static bool IsDefinedPurpose(NativeBootstrapEnrollmentPurpose purpose) =>
            purpose == NativeBootstrapEnrollmentPurpose.Bootstrap ||
            purpose == NativeBootstrapEnrollmentPurpose.Newcomer;

        private static string PurposeText(NativeBootstrapEnrollmentPurpose purpose) =>
            purpose == NativeBootstrapEnrollmentPurpose.Newcomer ? "newcomer" : "bootstrap";

        private static string PublishedText(NativeBootstrapEnrollmentPurpose purpose) =>
            purpose == NativeBootstrapEnrollmentPurpose.Newcomer ? "continuation" : "H2";

        private static bool IsActiveHost(HostEnrollment enrollment)
        {
            lock (Gate) return ReferenceEquals(activeHost, enrollment);
        }

        private static bool IsPublishedHostHeld(HostEnrollment enrollment)
        {
            lock (Gate)
                return ReferenceEquals(activeHost, enrollment) ||
                    redeliveries.Contains(enrollment);
        }

        private static bool IsActiveEntrant(EntrantEnrollment enrollment)
        {
            lock (Gate) return ReferenceEquals(activeEntrant, enrollment);
        }

        private static bool IsPosition(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value) &&
            Math.Abs(value) <= 1000000f;

        // Zero keeps the default; anything else must be a positive time no
        // longer than the default.
        private static bool IsDeadlineOverride(double seconds, double defaultSeconds) =>
            seconds == 0.0 || (seconds > 0.0 && seconds <= defaultSeconds);

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
