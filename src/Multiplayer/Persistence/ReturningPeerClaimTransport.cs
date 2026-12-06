using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum ReturningPeerClaimFailure
    {
        None,
        MissingClaim,
        Oversized,
        Truncated,
        UnknownVersion,
        InvalidField,
        TrailingData
    }

    internal enum ReturningPeerClaimDisposition
    {
        /// <summary>No claim was carried; the host must not infer one.</summary>
        NoClaim,
        /// <summary>The authenticated peer's record is the host's current record.</summary>
        Current,
        /// <summary>The authenticated peer's record is an ancestor; the host may carry it forward.</summary>
        CarryForward,
        /// <summary>The host's authoritative decision refused the claim.</summary>
        Refused,
        /// <summary>The claim names another peer or campaign.</summary>
        Foreign,
        /// <summary>The exact peer/transfer binding was already decided.</summary>
        Replayed,
        /// <summary>The transfer identity is presented under a different session or attempt.</summary>
        Stale,
        /// <summary>The claim payload is malformed or its binding is incomplete.</summary>
        Invalid,
        /// <summary>
        /// Ordinary-return lane only (never produced by <c>Accept</c>): the
        /// claim's ancestry is proven and the host's own record is at a higher
        /// character revision than the peer's claim, so the host's record is the
        /// one installed ("HostNewer"). A host record that is older, or that
        /// differs at the same character revision, is refused instead.
        /// </summary>
        Superseded,
        /// <summary>
        /// Ordinary-return lane only: the recording table, or this peer's share
        /// of it, is full. Nothing was recorded and nothing may be answered; it
        /// is never read as "no claim".
        /// </summary>
        TableFull
    }

    /// <summary>
    /// The bounded wire claim a returning peer may carry on its authenticated
    /// join. It is only the peer's own recorded lineage: the host still decides
    /// it against its own committed head and retained record. The layout is
    /// fixed (105 bytes, little-endian) and versioned; an absent payload is the
    /// only representation of no claim, and nothing here infers a claim from the
    /// current profile.
    /// <code>
    /// offset  size  field
    /// 0       1     schema version (1)
    /// 1       16    campaign id (GUID, .NET byte order)
    /// 17      8     recorded head revision (u64)
    /// 25      32    recorded head manifest hash
    /// 57      8     character steam id (u64)
    /// 65      8     character revision (u64)
    /// 73      32    character state digest
    /// </code>
    /// </summary>
    internal sealed class ReturningPeerClaim
    {
        internal const byte SchemaVersion = 1;
        internal const int EncodedBytes = 1 + 16 + 8 + CampaignHeadReference.DigestBytes +
            8 + 8 + CharacterRecordLineage.DigestBytes;

        private readonly byte[] headManifestHash;
        private readonly byte[] characterDigest;

        private ReturningPeerClaim(Guid campaignId, ulong headRevision,
            byte[] ownedHeadHash, ulong characterSteamId, ulong characterRevision,
            byte[] ownedCharacterDigest)
        {
            CampaignId = campaignId;
            HeadRevision = headRevision;
            headManifestHash = ownedHeadHash;
            CharacterSteamId = characterSteamId;
            CharacterRevision = characterRevision;
            characterDigest = ownedCharacterDigest;
        }

        internal Guid CampaignId { get; }
        internal ulong HeadRevision { get; }
        internal ulong CharacterSteamId { get; }
        internal ulong CharacterRevision { get; }
        internal byte[] GetHeadManifestHash() => (byte[])headManifestHash.Clone();
        internal byte[] GetCharacterDigest() => (byte[])characterDigest.Clone();

        internal static bool TryCreate(CharacterRecordLineage lineage,
            out ReturningPeerClaim claim, out ReturningPeerClaimFailure failure)
        {
            claim = null;
            if (lineage == null || lineage.Head == null)
            {
                failure = ReturningPeerClaimFailure.MissingClaim;
                return false;
            }
            return TryCreate(lineage.Head.CampaignId, lineage.Head.Revision,
                lineage.Head.GetDigest(), lineage.SteamId, lineage.CharacterRevision,
                lineage.GetCharacterDigest(), out claim, out failure);
        }

        internal static bool TryCreate(Guid campaignId, ulong headRevision,
            byte[] headManifestHashBytes, ulong characterSteamId,
            ulong characterRevision, byte[] characterDigestBytes,
            out ReturningPeerClaim claim, out ReturningPeerClaimFailure failure)
        {
            claim = null;
            if (campaignId == Guid.Empty || headRevision == 0UL ||
                characterSteamId == 0UL || characterRevision == 0UL)
            {
                failure = ReturningPeerClaimFailure.InvalidField;
                return false;
            }
            if (headManifestHashBytes == null ||
                headManifestHashBytes.Length != CampaignHeadReference.DigestBytes ||
                characterDigestBytes == null ||
                characterDigestBytes.Length != CharacterRecordLineage.DigestBytes)
            {
                failure = ReturningPeerClaimFailure.InvalidField;
                return false;
            }
            if (!CampaignHeadReference.TryCreate(campaignId, headRevision,
                    headManifestHashBytes, out _, out _) ||
                !CharacterRecordLineage.TryCreate(
                    CampaignHeadReference.TryCreate(campaignId, headRevision,
                        headManifestHashBytes, out CampaignHeadReference head, out _) ? head : null,
                    characterSteamId, characterRevision, characterDigestBytes,
                    out _, out _))
            {
                failure = ReturningPeerClaimFailure.InvalidField;
                return false;
            }
            claim = new ReturningPeerClaim(campaignId, headRevision,
                (byte[])headManifestHashBytes.Clone(), characterSteamId,
                characterRevision, (byte[])characterDigestBytes.Clone());
            failure = ReturningPeerClaimFailure.None;
            return true;
        }

        /// <summary>
        /// The claim an ordinary returning peer sends for the world it is being
        /// handed. <paramref name="recorded"/> is the peer's own local record,
        /// resolved by the caller from the incoming world and host (never from the
        /// previously loaded world). True means the answer is final: a null
        /// <paramref name="payload"/> is an explicit "no claim" (no record, a
        /// record that names another actor, or a record of another campaign than
        /// <paramref name="incomingCampaign"/>) and is never rewritten into a
        /// claim; otherwise the payload is the exact 105-byte claim. False means no
        /// answer could be built (an unbound actor or campaign, or a record that
        /// cannot be expressed as a claim) and nothing may be sent.
        /// </summary>
        internal static bool TryCreateForIncoming(CharacterRecordLineage recorded,
            ulong localActor, Guid incomingCampaign, out byte[] payload)
        {
            payload = null;
            if (localActor == 0UL || incomingCampaign == Guid.Empty) return false;
            if (recorded == null || recorded.Head == null ||
                recorded.SteamId != localActor ||
                recorded.Head.CampaignId != incomingCampaign)
                return true;
            if (!TryCreate(recorded, out ReturningPeerClaim claim, out _) ||
                !TryEncode(claim, out byte[] encoded))
                return false;
            payload = encoded;
            return true;
        }

        internal bool TryGetLineage(out CharacterRecordLineage lineage,
            out ReturningPeerClaimFailure failure)
        {
            lineage = null;
            if (!CampaignHeadReference.TryCreate(CampaignId, HeadRevision,
                    headManifestHash, out CampaignHeadReference head, out _))
            {
                failure = ReturningPeerClaimFailure.InvalidField;
                return false;
            }
            if (!CharacterRecordLineage.TryCreate(head, CharacterSteamId,
                    CharacterRevision, characterDigest, out lineage, out _))
            {
                failure = ReturningPeerClaimFailure.InvalidField;
                return false;
            }
            failure = ReturningPeerClaimFailure.None;
            return true;
        }

        internal static bool TryEncode(ReturningPeerClaim claim, out byte[] bytes)
        {
            bytes = null;
            if (claim == null) return false;
            using (var stream = new MemoryStream(EncodedBytes))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(SchemaVersion);
                writer.Write(claim.CampaignId.ToByteArray());
                writer.Write(claim.HeadRevision);
                writer.Write(claim.headManifestHash);
                writer.Write(claim.CharacterSteamId);
                writer.Write(claim.CharacterRevision);
                writer.Write(claim.characterDigest);
                writer.Flush();
                if (stream.Position != EncodedBytes) return false;
                bytes = stream.ToArray();
                return true;
            }
        }

        internal static bool TryDecode(byte[] bytes, out ReturningPeerClaim claim,
            out ReturningPeerClaimFailure failure)
        {
            claim = null;
            if (bytes == null || bytes.Length == 0)
            {
                failure = ReturningPeerClaimFailure.MissingClaim;
                return false;
            }
            if (bytes.Length > EncodedBytes)
            {
                failure = ReturningPeerClaimFailure.TrailingData;
                return false;
            }
            if (bytes.Length < EncodedBytes)
            {
                failure = ReturningPeerClaimFailure.Truncated;
                return false;
            }
            try
            {
                using (var stream = new MemoryStream(bytes, writable: false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadByte() != SchemaVersion)
                    {
                        failure = ReturningPeerClaimFailure.UnknownVersion;
                        return false;
                    }
                    byte[] campaignBytes = reader.ReadBytes(16);
                    ulong headRevision = reader.ReadUInt64();
                    byte[] headHash = reader.ReadBytes(CampaignHeadReference.DigestBytes);
                    ulong steamId = reader.ReadUInt64();
                    ulong characterRevision = reader.ReadUInt64();
                    byte[] characterDigest =
                        reader.ReadBytes(CharacterRecordLineage.DigestBytes);
                    if (stream.Position != EncodedBytes ||
                        campaignBytes.Length != 16 ||
                        headHash.Length != CampaignHeadReference.DigestBytes ||
                        characterDigest.Length != CharacterRecordLineage.DigestBytes)
                    {
                        failure = ReturningPeerClaimFailure.Truncated;
                        return false;
                    }
                    if (!TryCreate(new Guid(campaignBytes), headRevision, headHash,
                            steamId, characterRevision, characterDigest,
                            out claim, out failure))
                        return false;
                    failure = ReturningPeerClaimFailure.None;
                    return true;
                }
            }
            catch (EndOfStreamException)
            {
                failure = ReturningPeerClaimFailure.Truncated;
                return false;
            }
            catch (Exception)
            {
                failure = ReturningPeerClaimFailure.InvalidField;
                return false;
            }
        }
    }

    internal sealed class ReturningPeerClaimOutcome
    {
        internal ReturningPeerClaimOutcome(ReturningPeerClaimDisposition disposition,
            CharacterRecordDecision hostDecision, CharacterRecordLineage claim,
            string reason)
        {
            Disposition = disposition;
            HostDecision = hostDecision;
            Claim = claim;
            Reason = reason;
        }

        /// <summary>
        /// An outcome of the ordinary-return recording path. It states explicitly
        /// whether it carries a decision; <see cref="HostDecision"/> is derived
        /// from that decision and is a refusal whenever there is none.
        /// </summary>
        internal ReturningPeerClaimOutcome(ReturningPeerClaimDisposition disposition,
            ReturningOrdinaryDecision ordinaryDecision, CharacterRecordLineage claim,
            string reason, ReturningPeerClaimRefusalReason refusalReason)
        {
            Disposition = disposition;
            OrdinaryDecision = ordinaryDecision;
            HasOrdinaryDecision = ordinaryDecision != ReturningOrdinaryDecision.None;
            HostDecision = ReturningPeerClaimExchange.CascadeVerdictOf(ordinaryDecision);
            Claim = claim;
            Reason = reason;
            RefusalReason = refusalReason;
        }

        internal ReturningPeerClaimDisposition Disposition { get; }
        /// <summary>
        /// The carry-forward cascade's verdict. On the newcomer lane it is the
        /// host's decision. On the ordinary-return recording path it is only the
        /// coarse cascade verdict of <see cref="OrdinaryDecision"/> (a refusal
        /// when there is none) and must not be classified or answered: use
        /// <see cref="OrdinaryDecision"/>.
        /// </summary>
        internal CharacterRecordDecision HostDecision { get; }
        internal CharacterRecordLineage Claim { get; }
        internal string Reason { get; }
        /// <summary>
        /// True only when the ordinary-return recording path holds a decision for
        /// this frame (a new record or an exact replay). False for every other
        /// outcome, including everything <c>Accept</c> returns.
        /// </summary>
        internal bool HasOrdinaryDecision { get; }
        /// <summary>
        /// The recorded ordinary-return decision, or
        /// <see cref="ReturningOrdinaryDecision.None"/> when
        /// <see cref="HasOrdinaryDecision"/> is false.
        /// </summary>
        internal ReturningOrdinaryDecision OrdinaryDecision { get; }
        /// <summary>
        /// The refusal reason to answer with: the recorded decision's reason, or,
        /// for a <see cref="ReturningPeerClaimDisposition.Foreign"/> claim, which
        /// protocol refusal it is. None for everything that is not answered as a
        /// refusal.
        /// </summary>
        internal ReturningPeerClaimRefusalReason RefusalReason { get; }
    }

    /// <summary>
    /// Host-side acceptance of a returning peer's claim. The claim is bound to
    /// the exact authenticated peer, session, attempt and transfer by the
    /// caller; one decision is remembered per binding, and the host's own
    /// authoritative decision (for example
    /// <c>CheckpointPublicationStore.DecideReturnAtCurrent</c> over its own
    /// store) alone says whether the record is Current, CarryForward or refused.
    /// No claim means no decision, and no profile is consulted to invent one.
    /// <para>
    /// The newcomer lane uses <see cref="Accept"/>, which decides inside the call
    /// and keeps its first decision. The ordinary-return lane uses the recording
    /// path instead (<see cref="TryFindRecorded"/>, <see cref="Record"/>,
    /// <see cref="RetireSession"/>, <see cref="RetirePeer"/>): the caller decides
    /// outside the table, only a definitive decision is ever recorded (an
    /// unavailable one records nothing, so it can be asked again), one peer holds
    /// at most one decision per session and attempt (bound to the transfer that
    /// was decided), a replay of the exact payload under the exact session and
    /// attempt returns the same decision, and the table is bounded, per peer and
    /// in all, and never evicts.
    /// </para>
    /// <para>
    /// The two lanes never share one instance: the ordinary-return lane owns its
    /// own table. <see cref="Accept"/> does not know the recording path's rules
    /// (it would replay an ordinary decision as its own and its entries are not
    /// bounded), so the recording path refuses to read an entry it did not make,
    /// and an owner must never call both on one instance.
    /// </para>
    /// </summary>
    internal sealed class ReturningPeerClaimTransport
    {
        /// <summary>
        /// The most entries the recording path will hold. A lobby is at most four
        /// players and every entry is retired with its peer or session, so a full
        /// table is a fault: new keys are refused and nothing is evicted.
        /// </summary>
        internal const int MaximumRecorded = 64;

        /// <summary>
        /// The most entries one peer may hold in the recording path. A peer has
        /// one entry per session and attempt, so only attempts that were never
        /// retired add up; one member can therefore never fill the table for the
        /// others. At the bound that peer's new attempts are refused
        /// (<see cref="ReturningPeerClaimDisposition.TableFull"/>) and nothing is
        /// evicted.
        /// </summary>
        internal const int MaximumRecordedPerPeer = 8;

        private readonly object gate = new object();
        private readonly Dictionary<Key, Entry> entries = new Dictionary<Key, Entry>();

        private readonly struct Key : IEquatable<Key>
        {
            internal Key(ulong peer, Guid transferId)
            {
                Peer = peer;
                TransferId = transferId;
            }

            internal ulong Peer { get; }
            internal Guid TransferId { get; }

            public bool Equals(Key other) =>
                Peer == other.Peer && TransferId == other.TransferId;

            public override bool Equals(object value) => value is Key other && Equals(other);

            public override int GetHashCode() =>
                unchecked((Peer.GetHashCode() * 397) ^ TransferId.GetHashCode());
        }

        private sealed class Entry
        {
            internal object Session;
            internal object Attempt;
            internal CharacterRecordDecision Decision;

            /// <summary>
            /// The exact payload bytes the recording path decided: the 105-byte
            /// claim, or an empty array for an explicit no-claim. Null for an
            /// entry the newcomer lane's <c>Accept</c> made, which the recording
            /// path never treats as its own.
            /// </summary>
            internal byte[] Payload;

            /// <summary>
            /// The recording path's decision. <see cref="ReturningOrdinaryDecision.None"/>
            /// for an entry <c>Accept</c> made.
            /// </summary>
            internal ReturningOrdinaryDecision Ordinary;
        }

        internal ReturningPeerClaimOutcome Accept(ulong peer, object session,
            object attempt, Guid transferId, Guid campaignId, byte[] payload,
            Func<CharacterRecordLineage, CharacterRecordDecision> hostDecision)
        {
            if (payload == null || payload.Length == 0)
                return new ReturningPeerClaimOutcome(
                    ReturningPeerClaimDisposition.NoClaim,
                    default(CharacterRecordDecision), null,
                    "the peer carried no returning claim");
            if (peer == 0UL || session == null || attempt == null ||
                transferId == Guid.Empty || campaignId == Guid.Empty)
                return new ReturningPeerClaimOutcome(
                    ReturningPeerClaimDisposition.Invalid,
                    default(CharacterRecordDecision), null,
                    "the claim has no complete authenticated binding");
            if (!ReturningPeerClaim.TryDecode(payload, out ReturningPeerClaim claim,
                    out ReturningPeerClaimFailure failure) ||
                !claim.TryGetLineage(out CharacterRecordLineage lineage, out failure))
                return new ReturningPeerClaimOutcome(
                    ReturningPeerClaimDisposition.Invalid,
                    default(CharacterRecordDecision), null,
                    "the returning claim is malformed (" + failure + ")");
            if (claim.CampaignId != campaignId)
                return new ReturningPeerClaimOutcome(
                    ReturningPeerClaimDisposition.Foreign,
                    default(CharacterRecordDecision), lineage,
                    "the claim names another campaign");
            if (claim.CharacterSteamId != peer)
                return new ReturningPeerClaimOutcome(
                    ReturningPeerClaimDisposition.Foreign,
                    default(CharacterRecordDecision), lineage,
                    "the claim names another peer");
            if (hostDecision == null)
                return new ReturningPeerClaimOutcome(
                    ReturningPeerClaimDisposition.Refused,
                    default(CharacterRecordDecision), lineage,
                    "the host has no authoritative decision");

            var key = new Key(peer, transferId);
            lock (gate)
            {
                if (entries.TryGetValue(key, out Entry existing))
                {
                    bool sameBinding = ReferenceEquals(existing.Session, session) &&
                        ReferenceEquals(existing.Attempt, attempt);
                    return new ReturningPeerClaimOutcome(
                        sameBinding ? ReturningPeerClaimDisposition.Replayed :
                            ReturningPeerClaimDisposition.Stale,
                        existing.Decision, lineage,
                        sameBinding
                            ? "the exact claim binding was already decided"
                            : "the transfer identity is presented under another session or attempt");
                }

                CharacterRecordDecision decision;
                try
                {
                    decision = hostDecision(lineage);
                }
                catch (Exception)
                {
                    decision = CharacterRecordDecision.UnprovenAncestry;
                }
                entries[key] = new Entry
                {
                    Session = session,
                    Attempt = attempt,
                    Decision = decision
                };
                ReturningPeerClaimDisposition disposition =
                    decision == CharacterRecordDecision.Current
                        ? ReturningPeerClaimDisposition.Current
                        : decision == CharacterRecordDecision.CarryForward
                            ? ReturningPeerClaimDisposition.CarryForward
                            : ReturningPeerClaimDisposition.Refused;
                return new ReturningPeerClaimOutcome(disposition, decision, lineage,
                    "the host decision is " + decision);
            }
        }

        /// <summary>How many entries the table holds (diagnostics and tests).</summary>
        internal int RecordedCount
        {
            get
            {
                lock (gate) return entries.Count;
            }
        }

        /// <summary>
        /// Asks whether this frame is already answered. True means the frame needs
        /// no fresh decision and <paramref name="outcome"/> says what to do:
        /// <see cref="ReturningPeerClaimDisposition.Replayed"/> carries the one
        /// recorded decision to resend (only for the same payload under the same
        /// session and attempt, also when it arrives under another transfer of
        /// that attempt), <see cref="ReturningPeerClaimDisposition.Stale"/> means
        /// the transfer identity is presented under another session or attempt,
        /// and <see cref="ReturningPeerClaimDisposition.Invalid"/> means a
        /// different payload than the one this peer and attempt were decided for,
        /// a key held by another lane, a malformed payload or an incomplete
        /// binding. False means this peer holds no decision for the session and
        /// attempt: decide, then <see cref="Record"/>. A null or empty
        /// <paramref name="payload"/> is a no-claim frame. Nothing is changed.
        /// <para>
        /// <paramref name="session"/> and <paramref name="attempt"/> are compared
        /// by reference, so they must be the session binding and the attempt
        /// instance themselves; a value type would be boxed anew on every call and
        /// is refused as an incomplete binding.
        /// </para>
        /// </summary>
        internal bool TryFindRecorded(ulong peer, object session, object attempt,
            Guid transferId, byte[] payload, out ReturningPeerClaimOutcome outcome)
        {
            outcome = null;
            if (!IsCompleteBinding(peer, session, attempt, transferId))
            {
                outcome = NoDecision(ReturningPeerClaimDisposition.Invalid, null,
                    "the claim has no complete authenticated binding");
                return true;
            }
            if (!TryNormalize(payload, out byte[] exact, out CharacterRecordLineage lineage,
                    out string malformed))
            {
                outcome = NoDecision(ReturningPeerClaimDisposition.Invalid, null, malformed);
                return true;
            }

            lock (gate)
            {
                if (entries.TryGetValue(new Key(peer, transferId), out Entry existing))
                {
                    outcome = DescribeExisting(existing, session, attempt, exact, lineage);
                    return true;
                }
                if (TryFindForAttempt(peer, session, attempt, out Entry decided, out _))
                {
                    outcome = DescribeExisting(decided, session, attempt, exact, lineage);
                    return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Records one definitive decision for this peer, session and attempt,
        /// bound to the transfer it was decided under. Call it only with a
        /// decision the host actually reached: an unavailable verdict (and a host
        /// that could not read its records) is not a
        /// <see cref="ReturningOrdinaryDecision"/> and can never be recorded, so
        /// the claim can be decided again later. The claim must belong to the
        /// authenticated <paramref name="peer"/> and to
        /// <paramref name="campaignId"/> (the served campaign); a foreign one is
        /// refused and not recorded. A null or empty <paramref name="payload"/> is
        /// an explicit no-claim and is recorded only with
        /// <see cref="ReturningOrdinaryDecision.NoClaim"/>, which in turn is
        /// recorded only for a no-claim; a no-claim frame from a peer the served
        /// head holds no record for is the one exception and records
        /// <see cref="ReturningOrdinaryDecision.UnknownCharacter"/>.
        /// <para>
        /// True means a decision is recorded for this peer and attempt and
        /// <paramref name="outcome"/> carries it: the new decision, or the earlier
        /// one when an identical frame won a race or the same payload arrives
        /// under another transfer of the attempt (the earlier decision wins and is
        /// the one to answer). False means nothing was recorded:
        /// <see cref="ReturningPeerClaimDisposition.Foreign"/>,
        /// <see cref="ReturningPeerClaimDisposition.Stale"/>,
        /// <see cref="ReturningPeerClaimDisposition.Invalid"/> (malformed, an
        /// incomplete binding, a payload that differs from the one already decided
        /// for this peer and attempt, or a value that is not a decision) or
        /// <see cref="ReturningPeerClaimDisposition.TableFull"/>. When it returns
        /// false the caller answers nothing that installs. Existing entries are
        /// never replaced and never evicted.
        /// </para>
        /// </summary>
        internal bool Record(ulong peer, object session, object attempt, Guid transferId,
            Guid campaignId, byte[] payload, ReturningOrdinaryDecision decision,
            out ReturningPeerClaimOutcome outcome)
        {
            outcome = null;
            if (!IsCompleteBinding(peer, session, attempt, transferId) ||
                campaignId == Guid.Empty)
            {
                outcome = NoDecision(ReturningPeerClaimDisposition.Invalid, null,
                    "the claim has no complete authenticated binding");
                return false;
            }
            if (!TryNormalize(payload, out byte[] exact, out CharacterRecordLineage lineage,
                    out string malformed))
            {
                outcome = NoDecision(ReturningPeerClaimDisposition.Invalid, null, malformed);
                return false;
            }
            if (lineage != null && lineage.Head.CampaignId != campaignId)
            {
                outcome = new ReturningPeerClaimOutcome(ReturningPeerClaimDisposition.Foreign,
                    ReturningOrdinaryDecision.None, lineage,
                    "the claim names another campaign",
                    ReturningPeerClaimRefusalReason.DivergentCampaign);
                return false;
            }
            if (lineage != null && lineage.SteamId != peer)
            {
                outcome = new ReturningPeerClaimOutcome(ReturningPeerClaimDisposition.Foreign,
                    ReturningOrdinaryDecision.None, lineage,
                    "the claim names another peer",
                    ReturningPeerClaimRefusalReason.UnknownCharacter);
                return false;
            }
            if (!ReturningPeerClaimExchange.ClassifyOrdinary(decision,
                    out ReturningPeerClaimDisposition disposition,
                    out ReturningPeerClaimRefusalReason refusalReason) ||
                !IsDecisionForFrame(decision, lineage != null))
            {
                outcome = NoDecision(ReturningPeerClaimDisposition.Invalid, lineage,
                    "the decision is not definitive for this claim");
                return false;
            }

            var key = new Key(peer, transferId);
            lock (gate)
            {
                if (entries.TryGetValue(key, out Entry existing))
                {
                    outcome = DescribeExisting(existing, session, attempt, exact, lineage);
                    return outcome.Disposition == ReturningPeerClaimDisposition.Replayed;
                }
                // One peer holds one decision per session and attempt: a second
                // transfer of that attempt replays it for the same payload and is
                // refused for any other, so the attempt can never hold a refusal
                // and a no-claim side by side.
                if (TryFindForAttempt(peer, session, attempt, out Entry decided,
                        out int heldByPeer))
                {
                    outcome = DescribeExisting(decided, session, attempt, exact, lineage);
                    return outcome.Disposition == ReturningPeerClaimDisposition.Replayed;
                }
                if (heldByPeer >= MaximumRecordedPerPeer)
                {
                    outcome = NoDecision(ReturningPeerClaimDisposition.TableFull, lineage,
                        "this peer holds too many returning claim decisions");
                    return false;
                }
                if (entries.Count >= MaximumRecorded)
                {
                    outcome = NoDecision(ReturningPeerClaimDisposition.TableFull, lineage,
                        "the returning claim table is full");
                    return false;
                }
                entries[key] = new Entry
                {
                    Session = session,
                    Attempt = attempt,
                    Decision = ReturningPeerClaimExchange.CascadeVerdictOf(decision),
                    Payload = exact,
                    Ordinary = decision
                };
                outcome = new ReturningPeerClaimOutcome(disposition, decision, lineage,
                    "the host decision is " + decision, refusalReason);
                return true;
            }
        }

        /// <summary>
        /// Forgets every entry of one session (it ended or was replaced) and says
        /// how many it dropped. A claim presented later is decided fresh.
        /// </summary>
        internal int RetireSession(object session)
        {
            if (session == null) return 0;
            lock (gate)
            {
                var retired = new List<Key>();
                foreach (KeyValuePair<Key, Entry> pair in entries)
                    if (ReferenceEquals(pair.Value.Session, session))
                        retired.Add(pair.Key);
                for (int i = 0; i < retired.Count; i++) entries.Remove(retired[i]);
                return retired.Count;
            }
        }

        /// <summary>
        /// Forgets every entry of one peer (it left) and says how many it dropped.
        /// A claim presented later is decided fresh.
        /// </summary>
        internal int RetirePeer(ulong peer)
        {
            if (peer == 0UL) return 0;
            lock (gate)
            {
                var retired = new List<Key>();
                foreach (KeyValuePair<Key, Entry> pair in entries)
                    if (pair.Key.Peer == peer)
                        retired.Add(pair.Key);
                for (int i = 0; i < retired.Count; i++) entries.Remove(retired[i]);
                return retired.Count;
            }
        }

        /// <summary>
        /// The binding the recording path needs: an authenticated peer, a transfer
        /// and reference identities for the session and the attempt. They are
        /// compared by reference, so a value type (boxed anew on each call) could
        /// never match its own entry again and is refused here instead.
        /// </summary>
        private static bool IsCompleteBinding(ulong peer, object session, object attempt,
            Guid transferId)
            => peer != 0UL && transferId != Guid.Empty &&
                session != null && !session.GetType().IsValueType &&
                attempt != null && !attempt.GetType().IsValueType;

        /// <summary>
        /// A claim is decided by anything but NoClaim. A no-claim frame is decided
        /// NoClaim, or UnknownCharacter when the served head holds no record for
        /// the peer.
        /// </summary>
        private static bool IsDecisionForFrame(ReturningOrdinaryDecision decision,
            bool carriesClaim)
            => carriesClaim
                ? decision != ReturningOrdinaryDecision.NoClaim
                : decision == ReturningOrdinaryDecision.NoClaim ||
                    decision == ReturningOrdinaryDecision.UnknownCharacter;

        /// <summary>
        /// Finds the recording path's one entry of this peer under this exact
        /// session and attempt, whatever transfer it was decided under, and counts
        /// how many entries the peer holds. The caller holds the gate.
        /// </summary>
        private bool TryFindForAttempt(ulong peer, object session, object attempt,
            out Entry decided, out int heldByPeer)
        {
            decided = null;
            heldByPeer = 0;
            foreach (KeyValuePair<Key, Entry> pair in entries)
            {
                if (pair.Key.Peer != peer) continue;
                heldByPeer++;
                if (decided == null && pair.Value.Payload != null &&
                    ReferenceEquals(pair.Value.Session, session) &&
                    ReferenceEquals(pair.Value.Attempt, attempt))
                    decided = pair.Value;
            }
            return decided != null;
        }

        private static ReturningPeerClaimOutcome DescribeExisting(Entry existing,
            object session, object attempt, byte[] exact, CharacterRecordLineage lineage)
        {
            if (!ReferenceEquals(existing.Session, session) ||
                !ReferenceEquals(existing.Attempt, attempt))
                return NoDecision(ReturningPeerClaimDisposition.Stale, lineage,
                    "the transfer identity is presented under another session or attempt");
            if (existing.Payload == null || !BytesEqual(existing.Payload, exact) ||
                !ReturningPeerClaimExchange.ClassifyOrdinary(existing.Ordinary, out _,
                    out ReturningPeerClaimRefusalReason refusalReason))
                return NoDecision(ReturningPeerClaimDisposition.Invalid, lineage,
                    "this peer and attempt already hold a different claim");
            return new ReturningPeerClaimOutcome(ReturningPeerClaimDisposition.Replayed,
                existing.Ordinary, lineage,
                "the exact claim binding was already decided", refusalReason);
        }

        /// <summary>An outcome of the recording path that carries no decision.</summary>
        private static ReturningPeerClaimOutcome NoDecision(
            ReturningPeerClaimDisposition disposition, CharacterRecordLineage lineage,
            string reason)
            => new ReturningPeerClaimOutcome(disposition, ReturningOrdinaryDecision.None,
                lineage, reason, ReturningPeerClaimRefusalReason.None);

        /// <summary>
        /// A null or empty payload is an explicit no-claim (an empty exact array,
        /// no lineage); anything else must decode as a whole claim.
        /// </summary>
        private static bool TryNormalize(byte[] payload, out byte[] exact,
            out CharacterRecordLineage lineage, out string reason)
        {
            lineage = null;
            reason = null;
            if (payload == null || payload.Length == 0)
            {
                exact = new byte[0];
                return true;
            }
            exact = null;
            if (!ReturningPeerClaim.TryDecode(payload, out ReturningPeerClaim claim,
                    out ReturningPeerClaimFailure failure) ||
                !claim.TryGetLineage(out lineage, out failure))
            {
                lineage = null;
                reason = "the returning claim is malformed (" + failure + ")";
                return false;
            }
            exact = (byte[])payload.Clone();
            return true;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }
    }
}
