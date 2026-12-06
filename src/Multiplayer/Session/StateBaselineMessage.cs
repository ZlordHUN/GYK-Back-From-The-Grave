using System;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    public enum StateBaselineKind : byte
    {
        TechnologySnapshot = 1,
        TechnologyApplied = 2,
        TechnologyStale = 3,
        WorkerSnapshot = 4,
        WorkerApplied = 5,
        WorkerStale = 6,
        WeatherSharedSnapshot = 7,
        WeatherSharedApplied = 8,
        WeatherSharedStale = 9,
        QuestSharedSnapshot = 10,
        QuestSharedApplied = 11,
        QuestSharedStale = 12,
        ZoneNavSharedSnapshot = 13,
        ZoneNavSharedApplied = 14,
        ZoneNavSharedStale = 15,
        DungeonSavedSnapshot = 16,
        DungeonSavedApplied = 17,
        DungeonSavedStale = 18,
        InventorySnapshot = 19,
        InventoryApplied = 20,
        InventoryStale = 21,
        ParitySnapshot = 22,
        ParityApplied = 23,
        ParityStale = 24,
        CraftSnapshot = 25,
        CraftApplied = 26,
        CraftStale = 27,

        // The final convergence pair. Neither carries a subsystem snapshot: the notice is the
        // host telling a receiver "every lane you were offered is applied; this is the SHA-256
        // of the summary I hold" (no body, host to actor), and the report is the receiver's
        // answer with the canonical bytes of what it applied (actor to host). The sequence
        // names the notice attempt, 1 to the notice bound.
        ConvergenceNotice = 28,
        ConvergenceReport = 29,

        // The three optional refresh lanes. The *Snapshot values are lane ids only: the
        // refresh itself is not carried by this envelope (the world-object snapshot travels in
        // its own chunked envelope and the DLC payloads in theirs, both unchanged), so no
        // snapshot frame of these kinds exists and the codec refuses one. Only their receipts
        // are sent here, with the refresh's own sequence and the SHA-256 of its exact bytes.
        // A DLC lane can also be answered that it does not apply to this receiver.
        WorldObjectSnapshot = 30,
        WorldObjectApplied = 31,
        WorldObjectStale = 32,
        DlcRefugeeSnapshot = 33,
        DlcRefugeeApplied = 34,
        DlcRefugeeStale = 35,
        DlcRefugeeNotApplicable = 36,
        DlcTavernSnapshot = 37,
        DlcTavernApplied = 38,
        DlcTavernStale = 39,
        DlcTavernNotApplicable = 40,

        // The full-party checkpoint convergence pair. Confirmed carries no body:
        // the actor sends the SHA-256 of its canonical receipt and the head
        // revision as the sequence. The host compares only that digest with the
        // expected canonical receipt for this actor. Baseline carries the canonical
        // receipt itself (a bounded re-baseline), and Notice carries one proactive
        // head revision/digest notice.
        PartyLoadConfirmed = 41,
        PartyHeadNotice = 42,
        PartyHeadBaseline = 43,
        PartyHeadRecovery = 44,

        // The host's replay of later party heads to one recipient: an ordered, bounded run of
        // head deltas, each linked to the head before it, sent right after the notice that
        // names the newest head. The envelope sequence is that newest head's revision. The
        // receiver applies only the heads that chain from its own head and falls back to a
        // checkpoint at the first break (PartyHeadDeltaWireCodec).
        PartyHeadDeltas = 45,

        // A member's request for an authoritative world-object snapshot (actor to host, no body).
        // The sequence is the world-object sequence the member is waiting to pass (a u32, non-zero)
        // and the digest binds it to the world generation the member holds (WorldObjectResyncGate).
        // The host answers an admitted member of the current session with one targeted full
        // snapshot, rate-limited per member; every other request gets nothing.
        WorldObjectResync = 46
    }

    /// <summary>
    /// One immutable, targeted subsystem offer or receipt. A digest identifies
    /// the exact offered bytes; it does not authenticate the sender or prove
    /// application. The session coordinator owns those checks.
    /// </summary>
    public sealed class StateBaselineMessage
    {
        internal const int DigestBytes = 32;
        private readonly byte[] payload;
        private readonly byte[] digest;

        private StateBaselineMessage(StateReceiverReady request, StateBaselineKind kind,
            ulong sequence, byte[] sourcePayload, byte[] sourceDigest)
        {
            Request = request;
            Kind = kind;
            Sequence = sequence;
            payload = sourcePayload == null ? null : (byte[])sourcePayload.Clone();
            digest = (byte[])sourceDigest.Clone();
        }

        public StateReceiverReady Request { get; }
        public StateBaselineKind Kind { get; }
        public ulong Sequence { get; }
        public bool IsSnapshot => IsSnapshotKind(Kind);
        public bool IsApplied => Kind == StateBaselineKind.TechnologyApplied ||
            Kind == StateBaselineKind.WorkerApplied || Kind == StateBaselineKind.WeatherSharedApplied ||
            Kind == StateBaselineKind.QuestSharedApplied || Kind == StateBaselineKind.ZoneNavSharedApplied ||
            Kind == StateBaselineKind.DungeonSavedApplied || Kind == StateBaselineKind.InventoryApplied ||
            Kind == StateBaselineKind.ParityApplied || Kind == StateBaselineKind.CraftApplied ||
            Kind == StateBaselineKind.WorldObjectApplied || Kind == StateBaselineKind.DlcRefugeeApplied ||
            Kind == StateBaselineKind.DlcTavernApplied;
        public bool IsStale => Kind == StateBaselineKind.TechnologyStale ||
            Kind == StateBaselineKind.WorkerStale || Kind == StateBaselineKind.WeatherSharedStale ||
            Kind == StateBaselineKind.QuestSharedStale || Kind == StateBaselineKind.ZoneNavSharedStale ||
            Kind == StateBaselineKind.DungeonSavedStale || Kind == StateBaselineKind.InventoryStale ||
            Kind == StateBaselineKind.ParityStale || Kind == StateBaselineKind.CraftStale ||
            Kind == StateBaselineKind.WorldObjectStale || Kind == StateBaselineKind.DlcRefugeeStale ||
            Kind == StateBaselineKind.DlcTavernStale;
        public StateBaselineKind SnapshotKind => GetSnapshotKind(Kind);

        public byte[] CopyPayload() => payload == null ? null : (byte[])payload.Clone();
        internal byte[] CopyDigest() => (byte[])digest.Clone();

        public bool MatchesOffer(StateBaselineMessage other) =>
            EnsureEnvelopeCoverage() && other != null && other.EnsureEnvelopeCoverage() &&
            SnapshotKind == other.SnapshotKind && Request.LobbyId == other.Request.LobbyId &&
            Request.HostSteamId == other.Request.HostSteamId &&
            Request.SessionEpoch == other.Request.SessionEpoch &&
            Request.ActorSteamId == other.Request.ActorSteamId &&
            Request.RequestId == other.Request.RequestId && Sequence == other.Sequence &&
            MatchesDigest(other.digest);

        internal bool MatchesDigest(byte[] expected)
        {
            if (expected == null || expected.Length != DigestBytes) return false;
            int mismatch = 0;
            for (int index = 0; index < DigestBytes; index++)
                mismatch |= digest[index] ^ expected[index];
            return mismatch == 0;
        }

        public static bool TryCreateSnapshot(StateReceiverReady request, byte[] payload,
            out StateBaselineMessage message) =>
            TryCreateSnapshot(request, StateBaselineKind.TechnologySnapshot, payload, out message);

        public static bool TryCreateSnapshot(StateReceiverReady request, StateBaselineKind snapshotKind, byte[] payload,
            out StateBaselineMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage() ||
                !IsSnapshotKind(snapshotKind) || payload == null ||
                payload.Length < MinimumPayloadBytes(snapshotKind) ||
                payload.Length > MaximumPayloadBytes(snapshotKind))
                return false;
            try
            {
                // Freeze first: validation, digest and publication must all
                // describe the same bytes, not a caller-owned mutable alias.
                byte[] frozen = (byte[])payload.Clone();
                ulong sequence;
                if (snapshotKind == StateBaselineKind.TechnologySnapshot)
                {
                    if (!TechSnapshotCodec.TryDecode(frozen, request.LobbyId,
                            request.HostSteamId, request.SessionEpoch, out TechSnapshot snapshot))
                        return false;
                    sequence = snapshot.Sequence;
                }
                else if (snapshotKind == StateBaselineKind.WorkerSnapshot)
                {
                    if (!WorkerRegistryCodec.TryDecode(frozen, request.LobbyId,
                            request.HostSteamId, request.SessionEpoch, out WorkerRegistrySnapshot snapshot))
                        return false;
                    sequence = snapshot.Sequence;
                }
                else if (snapshotKind == StateBaselineKind.WeatherSharedSnapshot)
                {
                    if (!WeatherSnapshotCodec.TryDecode(frozen, request.LobbyId,
                            request.HostSteamId, request.SessionEpoch, out WeatherSnapshot snapshot))
                        return false;
                    sequence = snapshot.Sequence;
                }
                else if (snapshotKind == StateBaselineKind.QuestSharedSnapshot)
                {
                    if (!QuestMessageCodec.TryDecode(frozen, out QuestMessage snapshot) ||
                        snapshot.Subtype != 0 || snapshot.ActorSteamId != request.HostSteamId ||
                        snapshot.LobbyId != request.LobbyId || snapshot.HostSteamId != request.HostSteamId ||
                        snapshot.Epoch != request.SessionEpoch) return false;
                    sequence = snapshot.Sequence;
                }
                else if (snapshotKind == StateBaselineKind.DungeonSavedSnapshot)
                {
                    if (!DungeonSnapshotCodec.TryDecode(frozen, request.LobbyId,
                            request.HostSteamId, request.SessionEpoch, out DungeonRegistrySnapshot snapshot))
                        return false;
                    sequence = snapshot.Sequence;
                }
                else if (snapshotKind == StateBaselineKind.ParitySnapshot)
                {
                    if (!PlayerCampaignBaselineCodec.TryDecode(frozen,
                            out PlayerCampaignBaselineSnapshot snapshot) ||
                        snapshot.OriginSteamId != request.HostSteamId)
                        return false;
                    sequence = snapshot.Sequence;
                }
                else if (snapshotKind == StateBaselineKind.InventorySnapshot)
                {
                    // Inventory v2 has no application epoch in its body. The
                    // surrounding ready request binds these bytes to the
                    // lobby, host, target actor and current application epoch.
                    if (!InventorySnapshotV2Codec.TryDecodeFullHostBaseline(
                            frozen, request.HostSteamId,
                            out InventorySnapshotV2Codec.Snapshot snapshot))
                        return false;
                    sequence = snapshot.Sequence;
                }
                else if (snapshotKind == StateBaselineKind.CraftSnapshot)
                {
                    // Keep the complete GCRF wrapper. The subtype-zero check
                    // binds the body and sequence to this exact request scope.
                    if (!CraftMessageCodec.TryDecode(frozen, out CraftMessage snapshot) ||
                        snapshot.Subtype != CraftSnapshotCodec.SnapshotSubtype ||
                        snapshot.ActorSteamId != request.HostSteamId ||
                        snapshot.LobbyId != request.LobbyId || snapshot.HostSteamId != request.HostSteamId ||
                        snapshot.Epoch != request.SessionEpoch) return false;
                    sequence = snapshot.Sequence;
                }
                else
                {
                    if (!ZoneNavMessageCodec.TryDecode(frozen, out ZoneNavMessage snapshot) ||
                        snapshot.Subtype != 0 || snapshot.ActorSteamId != request.HostSteamId ||
                        snapshot.LobbyId != request.LobbyId || snapshot.HostSteamId != request.HostSteamId ||
                        snapshot.Epoch != request.SessionEpoch) return false;
                    sequence = snapshot.Sequence;
                }
                if (!IsValidSequence(snapshotKind, sequence)) return false;
                byte[] digest;
                using (SHA256 sha = SHA256.Create()) digest = sha.ComputeHash(frozen);
                if (!IsValidDigest(digest)) return false;
                message = new StateBaselineMessage(request, snapshotKind, sequence, frozen, digest);
                return true;
            }
            catch (Exception)
            {
                // Hash provider failure must not publish an unverifiable offer.
                message = null;
                return false;
            }
        }

        public static StateBaselineMessage CreateReceipt(StateBaselineMessage offer, StateBaselineKind kind)
        {
            if (!EnsureRecordTypeCoverage() || offer == null || !offer.EnsureEnvelopeCoverage() || !offer.IsSnapshot ||
                !IsReceiptKind(kind) || GetSnapshotKind(kind) != offer.SnapshotKind)
                return null;
            return new StateBaselineMessage(offer.Request, kind, offer.Sequence, null, offer.digest);
        }

        // A frame with no body: a nine-lane receipt, a refresh receipt or the convergence notice.
        internal static bool TryCreateDecodedReceipt(StateReceiverReady request, StateBaselineKind kind,
            ulong sequence, byte[] digest, out StateBaselineMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage() ||
                !(IsReceiptKind(kind) || IsRefreshReceiptKind(kind) ||
                  kind == StateBaselineKind.ConvergenceNotice ||
                  kind == StateBaselineKind.PartyLoadConfirmed ||
                  kind == StateBaselineKind.PartyHeadRecovery ||
                  kind == StateBaselineKind.WorldObjectResync) ||
                !IsValidSequence(kind, sequence) || !IsValidDigest(digest))
                return false;
            message = new StateBaselineMessage(request, kind, sequence, null, digest);
            return true;
        }

        /// <summary>
        /// The host's final convergence notice: every lane the receiver was offered is
        /// applied, and <paramref name="summarySha256"/> is the digest of the canonical
        /// summary the host holds. Its positive sequence is monotonic for one ready request,
        /// including across renewed summary episodes. It carries no state, only identities.
        /// </summary>
        public static bool TryCreateNotice(StateReceiverReady request, ulong attempt, byte[] summarySha256,
            out StateBaselineMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage() ||
                !IsValidSequence(StateBaselineKind.ConvergenceNotice, attempt) || !IsValidDigest(summarySha256))
                return false;
            message = new StateBaselineMessage(request, StateBaselineKind.ConvergenceNotice, attempt, null,
                (byte[])summarySha256.Clone());
            return true;
        }

        /// <summary>
        /// The receiver's report of what it applied, answering notice sequence
        /// <paramref name="attempt"/>. The bytes must be a well-formed canonical summary that
        /// names exactly this request; the digest is computed here, never supplied.
        /// </summary>
        public static bool TryCreateReport(StateReceiverReady request, ulong attempt, byte[] summaryBytes,
            out StateBaselineMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage() ||
                !IsValidSequence(StateBaselineKind.ConvergenceReport, attempt) || summaryBytes == null ||
                summaryBytes.Length < MinimumPayloadBytes(StateBaselineKind.ConvergenceReport) ||
                summaryBytes.Length > MaximumPayloadBytes(StateBaselineKind.ConvergenceReport))
                return false;
            try
            {
                byte[] frozen = (byte[])summaryBytes.Clone();
                if (!BaselineConvergenceSummary.TryParse(frozen, out ulong lobby, out ulong host, out ulong epoch,
                        out ulong actor, out ulong requestId, out _, out _, out _) ||
                    lobby != request.LobbyId || host != request.HostSteamId || epoch != request.SessionEpoch ||
                    actor != request.ActorSteamId || requestId != request.RequestId ||
                    !BaselineConvergenceSummary.TryHash(frozen, out byte[] digest))
                    return false;
                message = new StateBaselineMessage(request, StateBaselineKind.ConvergenceReport, attempt, frozen, digest);
                return true;
            }
            catch (Exception)
            {
                message = null;
                return false;
            }
        }

        /// <summary>
        /// The actor's confirmation that it built the host's canonical full-party receipt.
        /// The head revision is the sequence and the digest is the SHA-256 of the exact
        /// receipt bytes; the receipt itself stays local. The host compares the digest
        /// with the receipt it expected for this actor.
        /// </summary>
        internal static bool TryCreatePartyLoadConfirmed(StateReceiverReady request,
            ulong headRevision, byte[] receiptDigest, out StateBaselineMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage() ||
                !IsValidSequence(StateBaselineKind.PartyLoadConfirmed, headRevision) ||
                !IsValidDigest(receiptDigest)) return false;
            message = new StateBaselineMessage(request,
                StateBaselineKind.PartyLoadConfirmed, headRevision, null,
                (byte[])receiptDigest.Clone());
            return true;
        }

        /// <summary>
        /// The actor's bounded recovery request: the exact head revision and digest it
        /// still holds, or zero for a head it cannot name. The host may answer with a
        /// canonical party baseline when it has one for the same head.
        /// </summary>
        internal static bool TryCreatePartyHeadRecovery(StateReceiverReady request,
            ulong appliedHeadRevision, byte[] appliedHeadDigest,
            out StateBaselineMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage() ||
                !IsValidSequence(StateBaselineKind.PartyHeadRecovery, appliedHeadRevision) ||
                !IsValidDigest(appliedHeadDigest)) return false;
            message = new StateBaselineMessage(request,
                StateBaselineKind.PartyHeadRecovery, appliedHeadRevision, null,
                (byte[])appliedHeadDigest.Clone());
            return true;
        }

        /// <summary>
        /// The member's request for an authoritative world-object snapshot: the sequence it waits
        /// to pass and the digest that binds that sequence to the world generation it holds. No
        /// body; the host judges the session, the admission and the generation before it answers.
        /// </summary>
        internal static bool TryCreateWorldObjectResync(StateReceiverReady request,
            ulong worldGenerationId, ulong afterSequence, out StateBaselineMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage() ||
                worldGenerationId == 0UL || !IsValidSequence(StateBaselineKind.WorldObjectResync, afterSequence))
                return false;
            byte[] digest = WorldObjectResyncGate.Digest(worldGenerationId, afterSequence);
            if (!IsValidDigest(digest)) return false;
            message = new StateBaselineMessage(request,
                StateBaselineKind.WorldObjectResync, afterSequence, null, digest);
            return true;
        }

        internal static bool TryCreatePartyHeadNotice(StateReceiverReady request,
            byte[] noticeBody, ulong noticeSequence, out StateBaselineMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage() ||
                noticeBody == null || noticeBody.Length != MinimumPayloadBytes(
                    StateBaselineKind.PartyHeadNotice) ||
                !IsValidSequence(StateBaselineKind.PartyHeadNotice, noticeSequence) ||
                !PartyConvergenceWireCodec.TryDecodeNotice(noticeBody,
                    out ulong revision, out ulong previousRevision, out ulong bodySequence,
                    out byte[] digest) ||
                bodySequence != noticeSequence || revision == 0UL ||
                previousRevision >= revision) return false;
            byte[] frozen = (byte[])noticeBody.Clone();
            byte[] hash;
            using (SHA256 sha = SHA256.Create()) hash = sha.ComputeHash(frozen);
            if (!IsValidDigest(hash)) return false;
            message = new StateBaselineMessage(request,
                StateBaselineKind.PartyHeadNotice, noticeSequence, frozen, hash);
            return true;
        }

        /// <summary>
        /// The host's bounded replay of later heads for one recipient. The body must decode
        /// as a chained run; its last head's revision is the envelope sequence, so the frame
        /// names the head it brings the receiver to. Any malformed run is refused.
        /// </summary>
        internal static bool TryCreatePartyHeadDeltas(StateReceiverReady request,
            byte[] deltaBody, out StateBaselineMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage() ||
                deltaBody == null ||
                deltaBody.Length < MinimumPayloadBytes(StateBaselineKind.PartyHeadDeltas) ||
                deltaBody.Length > MaximumPayloadBytes(StateBaselineKind.PartyHeadDeltas) ||
                !PartyHeadDeltaWireCodec.TryDecode(deltaBody, out PartyHeadDelta[] heads))
                return false;
            ulong target = heads[heads.Length - 1].Revision;
            if (!IsValidSequence(StateBaselineKind.PartyHeadDeltas, target)) return false;
            byte[] frozen = (byte[])deltaBody.Clone();
            byte[] hash;
            using (SHA256 sha = SHA256.Create()) hash = sha.ComputeHash(frozen);
            if (!IsValidDigest(hash)) return false;
            message = new StateBaselineMessage(request,
                StateBaselineKind.PartyHeadDeltas, target, frozen, hash);
            return true;
        }

        internal static bool TryCreatePartyHeadBaseline(StateReceiverReady request,
            byte[] receiptBytes, ulong headRevision, out StateBaselineMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage() ||
                receiptBytes == null ||
                receiptBytes.Length < MinimumPayloadBytes(StateBaselineKind.PartyHeadBaseline) ||
                receiptBytes.Length > MaximumPayloadBytes(StateBaselineKind.PartyHeadBaseline) ||
                !PartyCheckpointLoadReceipt.TryParse(receiptBytes,
                    out PartyCheckpointLoadReceipt receipt) ||
                receipt.LocalActor != request.ActorSteamId ||
                receipt.HeadRevision != headRevision ||
                !IsValidSequence(StateBaselineKind.PartyHeadBaseline, headRevision))
                return false;
            byte[] frozen = (byte[])receiptBytes.Clone();
            byte[] digest = PartyConvergenceWireCodec.ReceiptDigest(receipt);
            if (!IsValidDigest(digest)) return false;
            message = new StateBaselineMessage(request,
                StateBaselineKind.PartyHeadBaseline, headRevision, frozen, digest);
            return true;
        }

        /// <summary>
        /// The receiver's receipt for an optional refresh lane: the refresh's own sequence (a u32,
        /// non-zero for the world-object lane) and the SHA-256 of its exact bytes, bound to the
        /// receiver's request.
        /// </summary>
        public static bool TryCreateRefreshReceipt(StateReceiverReady request, StateBaselineKind kind,
            ulong sequence, byte[] digest, out StateBaselineMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage() ||
                !IsRefreshReceiptKind(kind) || !IsValidSequence(kind, sequence) || !IsValidDigest(digest))
                return false;
            message = new StateBaselineMessage(request, kind, sequence, null, (byte[])digest.Clone());
            return true;
        }

        internal static bool EnsureRecordTypeCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.StateBaselineEnvelopePayloadId,
                typeof(StateBaselineMessage)) &&
            EnsureCraftKindVocabulary() &&
            StateReceiverReady.EnsureRecordTypeCoverage();

        private static bool EnsureCraftKindVocabulary() =>
            (byte)StateBaselineKind.CraftSnapshot == 25 &&
            (byte)StateBaselineKind.CraftApplied == 26 &&
            (byte)StateBaselineKind.CraftStale == 27 &&
            IsSnapshotKind(StateBaselineKind.CraftSnapshot) &&
            IsReceiptKind(StateBaselineKind.CraftApplied) && IsReceiptKind(StateBaselineKind.CraftStale) &&
            GetSnapshotKind(StateBaselineKind.CraftApplied) == StateBaselineKind.CraftSnapshot &&
            GetSnapshotKind(StateBaselineKind.CraftStale) == StateBaselineKind.CraftSnapshot &&
            IsValidSequence(StateBaselineKind.CraftSnapshot, 0UL) &&
            MinimumPayloadBytes(StateBaselineKind.CraftSnapshot) == CraftMessageCodec.MinimumPayloadBytes &&
            MaximumPayloadBytes(StateBaselineKind.CraftSnapshot) == CraftMessageCodec.MaxPayloadBytes;

        internal bool EnsureEnvelopeCoverage() =>
            EnsureRecordTypeCoverage() && Request != null && Request.EnsureEnvelopeCoverage() &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.StateBaselineEnvelopePayloadId, GetType());

        // The three optional refresh lanes' ids. They are lane ids only; no frame carries one.
        internal static bool IsRefreshLaneKind(StateBaselineKind kind) =>
            kind == StateBaselineKind.WorldObjectSnapshot || kind == StateBaselineKind.DlcRefugeeSnapshot ||
            kind == StateBaselineKind.DlcTavernSnapshot;

        // A receipt for one of the refresh lanes: sent by the receiver, no body.
        internal static bool IsRefreshReceiptKind(StateBaselineKind kind) =>
            kind == StateBaselineKind.WorldObjectApplied || kind == StateBaselineKind.WorldObjectStale ||
            kind == StateBaselineKind.DlcRefugeeApplied || kind == StateBaselineKind.DlcRefugeeStale ||
            kind == StateBaselineKind.DlcRefugeeNotApplicable ||
            kind == StateBaselineKind.DlcTavernApplied || kind == StateBaselineKind.DlcTavernStale ||
            kind == StateBaselineKind.DlcTavernNotApplicable;

        internal static bool IsNotApplicableKind(StateBaselineKind kind) =>
            kind == StateBaselineKind.DlcRefugeeNotApplicable || kind == StateBaselineKind.DlcTavernNotApplicable;

        // Every kind that may appear in a frame of this envelope.
        internal static bool IsWireKind(StateBaselineKind kind) =>
            IsSnapshotKind(kind) || IsReceiptKind(kind) || IsRefreshReceiptKind(kind) ||
            kind == StateBaselineKind.ConvergenceNotice || kind == StateBaselineKind.ConvergenceReport ||
            kind == StateBaselineKind.PartyLoadConfirmed ||
            kind == StateBaselineKind.PartyHeadNotice ||
            kind == StateBaselineKind.PartyHeadBaseline ||
            kind == StateBaselineKind.PartyHeadRecovery ||
            kind == StateBaselineKind.PartyHeadDeltas ||
            kind == StateBaselineKind.WorldObjectResync;

        // Frames the host authors and sends to the request's actor. Every other wire kind is
        // authored by the actor and sent to the host.
        internal static bool IsHostAuthoredKind(StateBaselineKind kind) =>
            IsSnapshotKind(kind) || kind == StateBaselineKind.ConvergenceNotice ||
            kind == StateBaselineKind.PartyHeadNotice ||
            kind == StateBaselineKind.PartyHeadBaseline ||
            kind == StateBaselineKind.PartyHeadDeltas;

        // The kinds that carry a body: a subsystem snapshot, or the receiver's report.
        internal static bool HasBody(StateBaselineKind kind) =>
            IsSnapshotKind(kind) || kind == StateBaselineKind.ConvergenceReport ||
            kind == StateBaselineKind.PartyHeadNotice ||
            kind == StateBaselineKind.PartyHeadBaseline ||
            kind == StateBaselineKind.PartyHeadDeltas;

        internal static bool IsReceiptKind(StateBaselineKind kind) =>
            kind == StateBaselineKind.TechnologyApplied || kind == StateBaselineKind.TechnologyStale ||
            kind == StateBaselineKind.WorkerApplied || kind == StateBaselineKind.WorkerStale ||
            kind == StateBaselineKind.WeatherSharedApplied || kind == StateBaselineKind.WeatherSharedStale ||
            kind == StateBaselineKind.QuestSharedApplied || kind == StateBaselineKind.QuestSharedStale ||
            kind == StateBaselineKind.ZoneNavSharedApplied || kind == StateBaselineKind.ZoneNavSharedStale ||
            kind == StateBaselineKind.DungeonSavedApplied || kind == StateBaselineKind.DungeonSavedStale ||
            kind == StateBaselineKind.InventoryApplied || kind == StateBaselineKind.InventoryStale ||
            kind == StateBaselineKind.ParityApplied || kind == StateBaselineKind.ParityStale ||
            kind == StateBaselineKind.CraftApplied || kind == StateBaselineKind.CraftStale;

        internal static bool IsSnapshotKind(StateBaselineKind kind) =>
            kind == StateBaselineKind.TechnologySnapshot || kind == StateBaselineKind.WorkerSnapshot ||
            kind == StateBaselineKind.WeatherSharedSnapshot || kind == StateBaselineKind.QuestSharedSnapshot ||
            kind == StateBaselineKind.ZoneNavSharedSnapshot || kind == StateBaselineKind.DungeonSavedSnapshot ||
            kind == StateBaselineKind.InventorySnapshot || kind == StateBaselineKind.ParitySnapshot ||
            kind == StateBaselineKind.CraftSnapshot;

        internal static bool IsValidSequence(StateBaselineKind kind, ulong sequence) =>
            kind == StateBaselineKind.WorldObjectResync
                ? sequence > 0UL && sequence <= uint.MaxValue :
            kind == StateBaselineKind.PartyLoadConfirmed ||
            kind == StateBaselineKind.PartyHeadRecovery
                ? sequence > 0UL :
            kind == StateBaselineKind.PartyHeadNotice ||
            kind == StateBaselineKind.PartyHeadBaseline ||
            kind == StateBaselineKind.PartyHeadDeltas
                ? sequence > 0UL :
            kind == StateBaselineKind.ConvergenceNotice || kind == StateBaselineKind.ConvergenceReport
                ? sequence > 0UL :
            // A refresh's own sequence is a u32. The world-object sync counts from one; the DLC sync
            // counts from zero, so zero is a real DLC payload and no world-object snapshot.
            IsRefreshReceiptKind(kind) || IsRefreshLaneKind(kind)
                ? GetSnapshotKind(kind) == StateBaselineKind.WorldObjectSnapshot
                    ? sequence > 0UL && sequence <= uint.MaxValue
                    : sequence <= uint.MaxValue :
            GetSnapshotKind(kind) == StateBaselineKind.QuestSharedSnapshot ||
            GetSnapshotKind(kind) == StateBaselineKind.ZoneNavSharedSnapshot ||
            GetSnapshotKind(kind) == StateBaselineKind.CraftSnapshot ? sequence <= uint.MaxValue :
            GetSnapshotKind(kind) == StateBaselineKind.InventorySnapshot
                ? sequence > 0UL && sequence <= uint.MaxValue
                : sequence != 0;

        internal static int MinimumPayloadBytes(StateBaselineKind kind) =>
            kind == StateBaselineKind.PartyHeadNotice ? PartyConvergenceWireCodec.NoticeBytes :
            kind == StateBaselineKind.PartyHeadDeltas ? PartyHeadDeltaWireCodec.MinimumBytes :
            kind == StateBaselineKind.PartyHeadBaseline ?
                PartyCheckpointLoadPolicy.ReceiptHeaderBytes +
                PartyCheckpointLoadPolicy.ReceiptMemberBytes +
                2 * PartyCheckpointLoadPolicy.DigestBytes + 1 :
            kind == StateBaselineKind.TechnologySnapshot ? TechSnapshotCodec.MinimumPayloadBytes :
            kind == StateBaselineKind.WorkerSnapshot ? WorkerRegistryCodec.HeaderBytes :
            kind == StateBaselineKind.WeatherSharedSnapshot ? WeatherSnapshotCodec.MinimumPayloadBytes :
            kind == StateBaselineKind.QuestSharedSnapshot ? QuestMessageCodec.HeaderBytes + QuestSnapshotCodec.MinimumPayloadBytes :
            // Navigation's v2 header plus the minimum possible DEFLATE framing;
            // the inner codec still validates the complete expanded snapshot.
            kind == StateBaselineKind.ZoneNavSharedSnapshot ? ZoneNavMessageCodec.HeaderBytes + ZoneNavSnapshotCodec.HeaderBytes + 2 :
            kind == StateBaselineKind.DungeonSavedSnapshot ? DungeonSnapshotCodec.HeaderBytes :
            kind == StateBaselineKind.ParitySnapshot ? PlayerCampaignBaselineCodec.HeaderBytes :
            kind == StateBaselineKind.InventorySnapshot ? InventorySnapshotV2Codec.MinimumFullSnapshotPayloadBytes :
            kind == StateBaselineKind.CraftSnapshot ? CraftMessageCodec.MinimumPayloadBytes :
            kind == StateBaselineKind.ConvergenceReport ? BaselineConvergenceSummary.MaxBytes : 0;

        internal static int MaximumPayloadBytes(StateBaselineKind kind) =>
            kind == StateBaselineKind.PartyHeadNotice ? PartyConvergenceWireCodec.NoticeBytes :
            kind == StateBaselineKind.PartyHeadDeltas ? PartyHeadDeltaWireCodec.MaximumBytes :
            kind == StateBaselineKind.PartyHeadBaseline ?
                PartyCheckpointLoadPolicy.ReceiptMaxBytes :
            kind == StateBaselineKind.TechnologySnapshot ? TechSnapshotCodec.MaxPayloadBytes :
            kind == StateBaselineKind.WorkerSnapshot ? WorkerRegistryCodec.MaxPayloadBytes :
            kind == StateBaselineKind.WeatherSharedSnapshot ? WeatherSnapshotCodec.MaxPayloadBytes :
            kind == StateBaselineKind.QuestSharedSnapshot ? QuestMessageCodec.MaxPayloadBytes :
            kind == StateBaselineKind.ZoneNavSharedSnapshot ? ZoneNavMessageCodec.MaxPayloadBytes :
            kind == StateBaselineKind.DungeonSavedSnapshot ? DungeonSnapshotCodec.MaxPayloadBytes :
            kind == StateBaselineKind.ParitySnapshot ? PlayerCampaignBaselineCodec.MaxPayloadBytes :
            kind == StateBaselineKind.InventorySnapshot ? InventorySnapshotV2Codec.MaxFrameBytes :
            kind == StateBaselineKind.CraftSnapshot ? CraftMessageCodec.MaxPayloadBytes :
            kind == StateBaselineKind.ConvergenceReport ? BaselineConvergenceSummary.MaxBytes : 0;

        internal static StateBaselineKind GetSnapshotKind(StateBaselineKind kind)
        {
            switch (kind)
            {
                case StateBaselineKind.TechnologySnapshot:
                case StateBaselineKind.TechnologyApplied:
                case StateBaselineKind.TechnologyStale:
                    return StateBaselineKind.TechnologySnapshot;
                case StateBaselineKind.WorkerSnapshot:
                case StateBaselineKind.WorkerApplied:
                case StateBaselineKind.WorkerStale:
                    return StateBaselineKind.WorkerSnapshot;
                case StateBaselineKind.WeatherSharedSnapshot:
                case StateBaselineKind.WeatherSharedApplied:
                case StateBaselineKind.WeatherSharedStale:
                    return StateBaselineKind.WeatherSharedSnapshot;
                case StateBaselineKind.QuestSharedSnapshot:
                case StateBaselineKind.QuestSharedApplied:
                case StateBaselineKind.QuestSharedStale:
                    return StateBaselineKind.QuestSharedSnapshot;
                case StateBaselineKind.ZoneNavSharedSnapshot:
                case StateBaselineKind.ZoneNavSharedApplied:
                case StateBaselineKind.ZoneNavSharedStale:
                    return StateBaselineKind.ZoneNavSharedSnapshot;
                case StateBaselineKind.DungeonSavedSnapshot:
                case StateBaselineKind.DungeonSavedApplied:
                case StateBaselineKind.DungeonSavedStale:
                    return StateBaselineKind.DungeonSavedSnapshot;
                case StateBaselineKind.InventorySnapshot:
                case StateBaselineKind.InventoryApplied:
                case StateBaselineKind.InventoryStale:
                    return StateBaselineKind.InventorySnapshot;
                case StateBaselineKind.ParitySnapshot:
                case StateBaselineKind.ParityApplied:
                case StateBaselineKind.ParityStale:
                    return StateBaselineKind.ParitySnapshot;
                case StateBaselineKind.CraftSnapshot:
                case StateBaselineKind.CraftApplied:
                case StateBaselineKind.CraftStale:
                    return StateBaselineKind.CraftSnapshot;
                case StateBaselineKind.WorldObjectSnapshot:
                case StateBaselineKind.WorldObjectApplied:
                case StateBaselineKind.WorldObjectStale:
                    return StateBaselineKind.WorldObjectSnapshot;
                case StateBaselineKind.DlcRefugeeSnapshot:
                case StateBaselineKind.DlcRefugeeApplied:
                case StateBaselineKind.DlcRefugeeStale:
                case StateBaselineKind.DlcRefugeeNotApplicable:
                    return StateBaselineKind.DlcRefugeeSnapshot;
                case StateBaselineKind.DlcTavernSnapshot:
                case StateBaselineKind.DlcTavernApplied:
                case StateBaselineKind.DlcTavernStale:
                case StateBaselineKind.DlcTavernNotApplicable:
                    return StateBaselineKind.DlcTavernSnapshot;
                default: return 0;
            }
        }

        private static bool IsValidDigest(byte[] value)
        {
            if (value == null || value.Length != DigestBytes) return false;
            int nonzero = 0;
            for (int index = 0; index < DigestBytes; index++) nonzero |= value[index];
            return nonzero != 0;
        }
    }

    /// <summary>
    /// The portable rules for the world-object resync request. The digest binds the requested
    /// sequence to a world generation, so a request made for another generation does not match and
    /// nothing is answered. The per-member limiter bounds the host's answers: one answer per
    /// <see cref="MinIntervalSeconds"/>, and at most <see cref="MaxAnswersPerWindow"/> in any
    /// <see cref="WindowSeconds"/> for each admitted member. The limiter is charged only once an
    /// answer has started, so a refused request changes nothing. The digest is an integrity binding,
    /// not a secret: it proves the request names this generation, not who sent it.
    /// </summary>
    public static class WorldObjectResyncGate
    {
        public const float MinIntervalSeconds = 2f;
        public const int MaxAnswersPerWindow = 4;
        public const float WindowSeconds = 60f;

        private static readonly byte[] Tag = { (byte)'G', (byte)'K', (byte)'W', (byte)'O', (byte)'R', (byte)'1' };

        public static byte[] Digest(ulong worldGenerationId, ulong afterSequence)
        {
            var bytes = new byte[Tag.Length + 16];
            Array.Copy(Tag, bytes, Tag.Length);
            for (int index = 0; index < 8; index++)
            {
                bytes[Tag.Length + index] = (byte)(worldGenerationId >> (8 * index));
                bytes[Tag.Length + 8 + index] = (byte)(afterSequence >> (8 * index));
            }
            using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        public static bool Matches(byte[] digest, ulong worldGenerationId, ulong afterSequence)
        {
            if (digest == null || digest.Length != StateBaselineMessage.DigestBytes ||
                worldGenerationId == 0UL || afterSequence == 0UL) return false;
            byte[] expected = Digest(worldGenerationId, afterSequence);
            int mismatch = 0;
            for (int index = 0; index < expected.Length; index++) mismatch |= expected[index] ^ digest[index];
            return mismatch == 0;
        }

        /// <summary>
        /// One host-side record per admitted member: the times of its started answers that are still
        /// inside the window. Released per member on departure and wholesale on teardown or epoch change.
        /// </summary>
        public sealed class Limiter
        {
            private readonly System.Collections.Generic.Dictionary<ulong, System.Collections.Generic.List<float>> answers =
                new System.Collections.Generic.Dictionary<ulong, System.Collections.Generic.List<float>>();

            public int Count => answers.Count;

            public int AnswersFor(ulong member) =>
                answers.TryGetValue(member, out System.Collections.Generic.List<float> times) ? times.Count : 0;

            /// <summary>Whether an answer for <paramref name="member"/> is within the bounds now. Charges nothing.</summary>
            public bool Allows(ulong member, float now)
            {
                if (member == 0UL) return false;
                if (!answers.TryGetValue(member, out System.Collections.Generic.List<float> times)) return true;
                Prune(times, now);
                if (times.Count == 0) return true;
                if (now - times[times.Count - 1] < MinIntervalSeconds) return false;
                return times.Count < MaxAnswersPerWindow;
            }

            /// <summary>Records one started answer for <paramref name="member"/>.</summary>
            public void Charge(ulong member, float now)
            {
                if (member == 0UL) return;
                if (!answers.TryGetValue(member, out System.Collections.Generic.List<float> times))
                {
                    times = new System.Collections.Generic.List<float>();
                    answers[member] = times;
                }
                Prune(times, now);
                times.Add(now);
            }

            public void Reset(ulong member) => answers.Remove(member);

            public void ResetAll() => answers.Clear();

            private static void Prune(System.Collections.Generic.List<float> times, float now) =>
                times.RemoveAll(time => now - time >= WindowSeconds);
        }
    }
}
