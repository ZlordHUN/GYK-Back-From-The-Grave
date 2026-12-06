using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    // The game-independent halves of the host checkpoint coordinator's production
    // adapters. Each class here owns a seam's refusal rules and takes the one game
    // read it needs as a delegate, so a solo host's checkpoint can be run end to end
    // against doubles. The delegates are bound to the game in
    // HostCheckpointProduction, which this file never names.

    // --------------------------------------------------------------------------
    // The switch for checkpoints of more than the host

    /// <summary>
    /// The one switch for a checkpoint of a roster of more than the host (the record round, the roster
    /// census, the composite record seam and the multiplayer save lane on both sides). It follows the
    /// player's setting <c>[Network] EnableMultiplayerTypedSave</c>, which is on by default: the game
    /// installs the setting's reader once at startup (<see cref="UseSetting"/>). With it off, or before
    /// any reader is installed, the census, the round and the composite seam all refuse exactly as they
    /// did before, and the host's save takes the interim redirect. Tests turn it on for a scope, and a
    /// source scan pins that no other production file does.
    /// </summary>
    internal static class HostCheckpointMultiMember
    {
        private static int enabled;
        private static Func<bool> setting;

        internal static bool IsEnabled
        {
            get
            {
                if (Volatile.Read(ref enabled) != 0) return true;
                Func<bool> read = Volatile.Read(ref setting);
                if (read == null) return false;
                try { return read(); }
                catch (Exception) { return false; }
            }
        }

        /// <summary>
        /// Installs the reader of the player's setting (null removes it). Returns what was installed
        /// before, so a test can put it back.
        /// </summary>
        internal static Func<bool> UseSetting(Func<bool> reader) => Interlocked.Exchange(ref setting, reader);

        /// <summary>Turns the switch on until the scope is disposed, which restores what it was.</summary>
        internal static IDisposable EnableScope() => new Scope(1);

        private sealed class Scope : IDisposable
        {
            private readonly int previous;
            private int disposed;

            internal Scope(int value)
            {
                previous = Interlocked.Exchange(ref enabled, value);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0) Volatile.Write(ref enabled, previous);
            }
        }
    }

    // --------------------------------------------------------------------------
    // Census

    /// <summary>Why no census could be made.</summary>
    internal enum HostCheckpointCensusRefusal : byte
    {
        None = 0,

        /// <summary>No accepted host session could be read.</summary>
        SessionUnavailable,

        /// <summary>This process is not the host of the accepted session.</summary>
        NotHost,

        /// <summary>A remote player is admitted, so the roster is more than the host.</summary>
        RemotePlayerAdmitted,

        /// <summary>
        /// The admitted players are not a roster of two to four unique nonzero actors that
        /// includes the host once.
        /// </summary>
        InvalidRoster
    }

    /// <summary>
    /// Reads the accepted session's facts now. It must be a passive in-memory read
    /// (no Steam or native query, no lease, no store): the census runs inside the
    /// stopped-save cut's fence and under the publication lease.
    /// </summary>
    internal delegate bool HostCheckpointSessionReader(out ulong lobbyId, out ulong sessionEpoch,
        out ulong hostSteamId, out ulong localActorSteamId, out bool localIsHost,
        out int admittedRemotePlayers);

    /// <summary>
    /// The same passive reading, naming the remote players whose lobby admission completed
    /// instead of counting them. Only a census built with the multi-member switch on uses it.
    /// </summary>
    internal delegate bool HostCheckpointRosterReader(out ulong lobbyId, out ulong sessionEpoch,
        out ulong hostSteamId, out ulong localActorSteamId, out bool localIsHost,
        out IReadOnlyList<ulong> admittedRemoteActors);

    /// <summary>
    /// The census of a roster of one. A checkpoint of more than the host needs every
    /// other member's fresh record, and no carrier for a client's record exists yet,
    /// so a session with an admitted remote player has no census here.
    /// </summary>
    internal static class HostCheckpointCensusPolicy
    {
        /// <summary>
        /// The accepted session's id, derived from what identifies it (its lobby, its
        /// epoch and its host) so that two readings of one session agree and a replaced
        /// session differs.
        /// </summary>
        internal static Guid DeriveSessionId(ulong lobbyId, ulong sessionEpoch, ulong hostSteamId)
        {
            byte[] label = Encoding.ASCII.GetBytes("gkcoop.host-checkpoint.session.v1");
            var material = new byte[label.Length + 3 * sizeof(ulong)];
            Buffer.BlockCopy(label, 0, material, 0, label.Length);
            Buffer.BlockCopy(BitConverter.GetBytes(lobbyId), 0, material, label.Length,
                sizeof(ulong));
            Buffer.BlockCopy(BitConverter.GetBytes(sessionEpoch), 0, material,
                label.Length + sizeof(ulong), sizeof(ulong));
            Buffer.BlockCopy(BitConverter.GetBytes(hostSteamId), 0, material,
                label.Length + 2 * sizeof(ulong), sizeof(ulong));
            byte[] digest;
            using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(material);
            var id = new byte[16];
            Buffer.BlockCopy(digest, 0, id, 0, id.Length);
            return new Guid(id);
        }

        /// <summary>
        /// Builds the census from one reading. A process that is not the host still
        /// gets a census (with the local-host flag false) so the coordinator can answer
        /// "not the host"; a host with an admitted remote player gets none.
        /// </summary>
        internal static bool TryBuild(ulong lobbyId, ulong sessionEpoch, ulong hostSteamId,
            ulong localActorSteamId, bool localIsHost, int admittedRemotePlayers,
            out HostCheckpointCensus census, out HostCheckpointCensusRefusal refusal)
        {
            census = null;
            refusal = HostCheckpointCensusRefusal.SessionUnavailable;
            if (lobbyId == 0UL || sessionEpoch == 0UL || hostSteamId == 0UL ||
                localActorSteamId == 0UL || admittedRemotePlayers < 0) return false;

            bool isHost = localIsHost && localActorSteamId == hostSteamId;
            if (isHost && admittedRemotePlayers > 0)
            {
                refusal = HostCheckpointCensusRefusal.RemotePlayerAdmitted;
                return false;
            }
            if (!HostCheckpointCensus.TryCreate(DeriveSessionId(lobbyId, sessionEpoch, hostSteamId),
                    hostSteamId, localActorSteamId, isHost, new[] { hostSteamId },
                    out census))
            {
                census = null;
                return false;
            }
            refusal = isHost ? HostCheckpointCensusRefusal.None : HostCheckpointCensusRefusal.NotHost;
            return true;
        }

        /// <summary>
        /// Builds the census of the host and every remote actor whose lobby admission
        /// completed: two to four unique nonzero actors, the host once. Only the host can
        /// know them, so a process that is not the host gets the host alone, with the
        /// local-host flag false, and the coordinator answers "not the host". With the
        /// multi-member switch off, any remote actor leaves no census, exactly as
        /// <see cref="TryBuild"/> does for a count.
        /// </summary>
        internal static bool TryBuildRoster(ulong lobbyId, ulong sessionEpoch, ulong hostSteamId,
            ulong localActorSteamId, bool localIsHost, IReadOnlyList<ulong> admittedRemoteActors,
            out HostCheckpointCensus census, out HostCheckpointCensusRefusal refusal)
        {
            census = null;
            refusal = HostCheckpointCensusRefusal.SessionUnavailable;
            if (lobbyId == 0UL || sessionEpoch == 0UL || hostSteamId == 0UL ||
                localActorSteamId == 0UL || admittedRemoteActors == null) return false;

            bool isHost = localIsHost && localActorSteamId == hostSteamId;
            var roster = new List<ulong>(CheckpointManifest.MaxActivePlayers) { hostSteamId };
            if (isHost)
            {
                int remote;
                try { remote = admittedRemoteActors.Count; }
                catch (Exception) { return false; }
                if (remote > 0 && !HostCheckpointMultiMember.IsEnabled)
                {
                    refusal = HostCheckpointCensusRefusal.RemotePlayerAdmitted;
                    return false;
                }
                if (remote < 0 || remote >= CheckpointManifest.MaxActivePlayers)
                {
                    refusal = HostCheckpointCensusRefusal.InvalidRoster;
                    return false;
                }
                for (int i = 0; i < remote; i++)
                {
                    ulong actor;
                    try { actor = admittedRemoteActors[i]; }
                    catch (Exception) { return false; }
                    if (actor == 0UL || roster.Contains(actor))
                    {
                        refusal = HostCheckpointCensusRefusal.InvalidRoster;
                        return false;
                    }
                    roster.Add(actor);
                }
            }
            if (!HostCheckpointCensus.TryCreate(DeriveSessionId(lobbyId, sessionEpoch, hostSteamId),
                    hostSteamId, localActorSteamId, isHost, roster, out census))
            {
                census = null;
                refusal = HostCheckpointCensusRefusal.InvalidRoster;
                return false;
            }
            refusal = isHost ? HostCheckpointCensusRefusal.None : HostCheckpointCensusRefusal.NotHost;
            return true;
        }

        internal static string Describe(HostCheckpointCensusRefusal refusal)
        {
            switch (refusal)
            {
                case HostCheckpointCensusRefusal.SessionUnavailable:
                    return "no accepted host session is available";
                case HostCheckpointCensusRefusal.NotHost:
                    return "this player is not the host of the session";
                case HostCheckpointCensusRefusal.RemotePlayerAdmitted:
                    return "another player is admitted to this session; a checkpoint of more " +
                        "than the host needs the character-record carrier, which does not exist yet";
                case HostCheckpointCensusRefusal.InvalidRoster:
                    return "the admitted players are not a roster of two to four unique players " +
                        "that includes the host";
                default:
                    return string.Empty;
            }
        }
    }

    /// <summary>
    /// The census seam over one passive session reader: the count reader of a roster of one
    /// (the production wiring) or, for a roster of two to four, the roster reader.
    /// </summary>
    internal sealed class HostCheckpointSessionCensus : IHostCheckpointCensus
    {
        private readonly HostCheckpointSessionReader reader;
        private readonly HostCheckpointRosterReader rosterReader;
        private int lastRefusal;

        internal HostCheckpointSessionCensus(HostCheckpointSessionReader sessionReader)
        {
            if (sessionReader == null) throw new ArgumentNullException(nameof(sessionReader));
            reader = sessionReader;
        }

        /// <summary>
        /// A census of the host and the remote actors the reader names. With the
        /// multi-member switch off it refuses an admitted remote actor like the count reader.
        /// </summary>
        internal HostCheckpointSessionCensus(HostCheckpointRosterReader sessionRosterReader)
        {
            if (sessionRosterReader == null)
                throw new ArgumentNullException(nameof(sessionRosterReader));
            rosterReader = sessionRosterReader;
        }

        /// <summary>Why the most recent reading produced no census; None after a success.</summary>
        internal HostCheckpointCensusRefusal LastRefusal
            => (HostCheckpointCensusRefusal)Volatile.Read(ref lastRefusal);

        public bool TryRead(out HostCheckpointCensus census)
        {
            census = null;
            bool read;
            ulong lobby = 0UL, epoch = 0UL, host = 0UL, local = 0UL;
            bool localIsHost = false;
            int remote = 0;
            IReadOnlyList<ulong> actors = null;
            try
            {
                read = rosterReader != null
                    ? rosterReader(out lobby, out epoch, out host, out local, out localIsHost, out actors)
                    : reader(out lobby, out epoch, out host, out local, out localIsHost, out remote);
            }
            catch (Exception) { read = false; }
            if (!read)
            {
                Volatile.Write(ref lastRefusal, (int)HostCheckpointCensusRefusal.SessionUnavailable);
                return false;
            }
            HostCheckpointCensusRefusal refusal;
            bool built = rosterReader != null
                ? HostCheckpointCensusPolicy.TryBuildRoster(lobby, epoch, host, local, localIsHost,
                    actors, out census, out refusal)
                : HostCheckpointCensusPolicy.TryBuild(lobby, epoch, host, local, localIsHost,
                    remote, out census, out refusal);
            Volatile.Write(ref lastRefusal, (int)refusal);
            if (!built) census = null;
            return built;
        }
    }

    // --------------------------------------------------------------------------
    // Live head

    /// <summary>
    /// Reads the head the active session's enrollment authenticates, through the
    /// campaign store. It may take leases, so it is only ever called outside the
    /// publication lease; it is never a global, unauthenticated head accessor.
    /// </summary>
    internal delegate bool HostCheckpointHeadReader(out CampaignRevisionReference head);

    internal sealed class HostCheckpointReaderLiveHead : IHostCheckpointLiveHead
    {
        private readonly HostCheckpointHeadReader reader;

        internal HostCheckpointReaderLiveHead(HostCheckpointHeadReader headReader)
        {
            if (headReader == null) throw new ArgumentNullException(nameof(headReader));
            reader = headReader;
        }

        public bool TryRead(out CampaignRevisionReference head)
        {
            head = null;
            try
            {
                if (!reader(out CampaignRevisionReference read) || read == null ||
                    read.CampaignId == Guid.Empty) return false;
                head = read;
                return true;
            }
            catch (Exception)
            {
                head = null;
                return false;
            }
        }
    }

    // --------------------------------------------------------------------------
    // The host's own record

    /// <summary>
    /// Produces the encoded record of the local host's live character at the revision
    /// the query names. The game-bound producer behind it captures the live profile
    /// with the profile's own checkpoint serializer; this adapter only admits whom it
    /// may be asked about.
    /// </summary>
    internal delegate bool HostCheckpointHostRecordProducer(HostCheckpointMemberQuery query,
        out byte[] encodedRecord, out string refusal);

    internal sealed class HostCheckpointHostRecords : IHostCheckpointMemberRecords
    {
        private readonly HostCheckpointHostRecordProducer producer;

        internal HostCheckpointHostRecords(HostCheckpointHostRecordProducer hostRecordProducer)
        {
            if (hostRecordProducer == null)
                throw new ArgumentNullException(nameof(hostRecordProducer));
            producer = hostRecordProducer;
        }

        public bool TryPrepare(HostCheckpointMemberQuery query, out byte[] encodedRecord,
            out string refusal)
        {
            encodedRecord = null;
            refusal = "the host's record could not be prepared";
            HostCheckpointCensus census = query?.Context?.Census;
            if (census == null || query.ExpectedRevision == 0UL) return false;

            // A record travels from its own character's process only. Only the local
            // host's is reachable here; another member's has no carrier yet.
            if (!census.LocalIsHost || query.ActorSteamId != census.HostSteamId ||
                query.ActorSteamId != census.LocalActorSteamId)
            {
                refusal = "only the local host's own record can be collected; another " +
                    "member's record has no carrier yet";
                return false;
            }

            byte[] bytes;
            string reason;
            bool produced;
            try { produced = producer(query, out bytes, out reason); }
            catch (Exception)
            {
                refusal = "the host record producer threw";
                return false;
            }
            if (!produced)
            {
                if (!string.IsNullOrEmpty(reason)) refusal = reason;
                return false;
            }
            if (bytes == null || bytes.Length == 0)
            {
                refusal = "the host record producer returned no record";
                return false;
            }
            encodedRecord = (byte[])bytes.Clone();
            refusal = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// What a live-captured record carries forward from the record the parent holds
    /// for the same member. The fresh body replaces the old one; everything the member
    /// already received must survive the revision, or the next load would deliver it
    /// again.
    /// </summary>
    internal static class HostCheckpointCarriedSidecars
    {
        /// <summary>
        /// Builds the v2 sidecars for <paramref name="revision"/>: the parent's grant
        /// receipts carried unchanged (a parent without sidecars has none), and an
        /// empty artifact section bound to the fresh body's digest. A parent that
        /// carries artifact projections is refused rather than guessed across
        /// revisions, exactly as an enrollment re-frame refuses it.
        /// </summary>
        internal static bool TryBuild(byte[] parentCapsule, ulong owner, ulong revision,
            byte[] freshBodyDigest, out CampaignCharacterCapsuleGrantReceipts receipts,
            out CampaignCharacterArtifactProjectionSection artifacts, out string refusal)
        {
            receipts = null;
            artifacts = null;
            refusal = "the member's carried receipts could not be built";
            if (owner == 0UL || revision < 2UL || freshBodyDigest == null ||
                freshBodyDigest.Length != 32 || parentCapsule == null ||
                !CampaignCharacterRecordCodec.TryDecodeOpaque(parentCapsule,
                    out CampaignCharacterRecordFrame parent, out _) || parent == null ||
                parent.SteamId != owner || parent.CharacterRevision != revision - 1UL)
                return false;

            try
            {
                if (!CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(parent.EncodingVersion))
                {
                    receipts = CampaignCharacterCapsuleGrantReceipts.CreateEmpty(owner, revision);
                }
                else
                {
                    if (parent.GrantReceipts == null || parent.ArtifactProjections == null)
                        return false;
                    if (parent.ArtifactProjections.Count != 0)
                    {
                        refusal = "the member's record carries artifact projections, which a " +
                            "live capture does not re-derive across revisions";
                        return false;
                    }
                    var rows = new CampaignCharacterCapsuleGrantReceipt[parent.GrantReceipts.Count];
                    for (int i = 0; i < rows.Length; i++) rows[i] = parent.GrantReceipts.GetReceipt(i);
                    if (!CampaignCharacterCapsuleGrantReceipts.TryCreatePassive(owner, revision,
                            rows, out receipts, out _))
                        return false;
                }
                if (!CampaignCharacterArtifactProjectionSection.CreateEmpty(owner, revision,
                        freshBodyDigest, out artifacts, out _))
                {
                    receipts = null;
                    artifacts = null;
                    return false;
                }
            }
            catch (Exception)
            {
                receipts = null;
                artifacts = null;
                return false;
            }
            refusal = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// The grant tracker's seam for one character's record: when the session tracks the character's grant
    /// transaction on this head at this target revision, the profile body and the receipts are taken as
    /// one pair (see <see cref="PersonalGrantCharacterTracker.TryCaptureRecordParts"/>); otherwise the
    /// caller keeps the receipts the parent record carries.
    /// </summary>
    internal delegate PersonalGrantCaptureStatus HostCheckpointGrantPair(
        CampaignRevisionReference head, ulong actorSteamId, ulong expectedRevision,
        byte[] parentCapsule, Func<bool> isCurrent, Func<byte[]> captureProfileBody,
        Func<byte[]> readCapturedBodyDigest, out CampaignCharacterCapsuleGrantReceipts receipts,
        out CampaignCharacterArtifactProjectionSection artifacts, out byte[] profileBody,
        out int unresolvedDeliveries, out string refusal);

    /// <summary>
    /// The one place the host's own record gets its body and its sidecars (Phase A slice NP3, the grant
    /// chain's seam swap). A character whose grant transaction the tracker holds for this head and revision
    /// is captured as a pair: the body is read inside the transaction, after every delivery whose receipt it
    /// carries, and the receipts are framed with that very body
    /// (<see cref="DurableGrantCharacterRecord.TryBuildSidecars"/>, through the tracker). A delivery whose
    /// native outcome is unresolved is simply not in the pair: its event stays owed, a later duplicate is
    /// accepted and a lost item never is. A pair that cannot be taken refuses the member. A character the
    /// tracker does not hold is captured as before and keeps the receipts the parent carried
    /// (<see cref="HostCheckpointCarriedSidecars.TryBuild"/>, which is the same thing with no deliveries).
    /// </summary>
    internal static class HostCheckpointMemberParts
    {
        /// <param name="pair">The tracker's seam; null means no tracker (every member is untracked).</param>
        /// <param name="captureLive">
        /// Captures the live character and its canonical body once; null on success, else the refusal in
        /// plain words. The caller holds what it captured.
        /// </param>
        /// <param name="bodyBytes">The captured body's exact bytes, valid after <paramref name="captureLive"/>.</param>
        /// <param name="bodyDigest">The digest of that very body as the serializer will bind it.</param>
        internal static bool TryBuild(HostCheckpointGrantPair pair, CampaignRevisionReference head,
            ulong actorSteamId, ulong expectedRevision, byte[] parentCapsule, Func<bool> isCurrent,
            Func<string> captureLive, Func<byte[]> bodyBytes, Func<byte[]> bodyDigest,
            out CampaignCharacterCapsuleGrantReceipts receipts,
            out CampaignCharacterArtifactProjectionSection artifacts, out string refusal)
        {
            receipts = null;
            artifacts = null;
            refusal = "the member's record parts could not be built";
            if (head == null || actorSteamId == 0UL || parentCapsule == null || isCurrent == null ||
                captureLive == null || bodyBytes == null || bodyDigest == null) return false;

            string captured = null;
            PersonalGrantCaptureStatus status = PersonalGrantCaptureStatus.NotTracked;
            string grantRefusal = string.Empty;
            if (pair != null)
            {
                try
                {
                    status = pair(head, actorSteamId, expectedRevision, parentCapsule, isCurrent,
                        () =>
                        {
                            captured = captureLive();
                            return captured == null ? bodyBytes() : null;
                        },
                        bodyDigest, out receipts, out artifacts, out _, out _, out grantRefusal);
                }
                catch (Exception)
                {
                    receipts = null;
                    artifacts = null;
                    refusal = "the member's grant capture failed unexpectedly";
                    return false;
                }
            }
            if (status == PersonalGrantCaptureStatus.Captured)
            {
                if (receipts == null || artifacts == null)
                {
                    receipts = null;
                    artifacts = null;
                    return false;
                }
                refusal = string.Empty;
                return true;
            }
            receipts = null;
            artifacts = null;
            if (status == PersonalGrantCaptureStatus.Refused)
            {
                // The body's own refusal is the more useful reason when it was the body that failed.
                refusal = !string.IsNullOrEmpty(captured) ? captured
                    : string.IsNullOrEmpty(grantRefusal) ? "the member's grant pair was refused" : grantRefusal;
                return false;
            }

            captured = captureLive();
            if (captured != null)
            {
                refusal = captured;
                return false;
            }
            return HostCheckpointCarriedSidecars.TryBuild(parentCapsule, actorSteamId, expectedRevision,
                bodyDigest(), out receipts, out artifacts, out refusal);
        }
    }

    // --------------------------------------------------------------------------
    // Native capture

    /// <summary>
    /// Captures the host's native serializer output to detached bytes. It is the game
    /// port over <c>CheckpointNativeCapture.TryCaptureHost</c> and writes no native file.
    /// </summary>
    internal delegate bool HostCheckpointNativeCaptureFunc(HostCheckpointContext context,
        out byte[] nativeData, out byte[] nativeInfo, out string diagnosticSlot,
        out string refusal);

    /// <summary>
    /// Reads the native root-member digests of the exact captured bytes (WP-11 S2). The
    /// production binding is the bounded reader behind the native binary profile; it
    /// refuses what the plain walk refuses, and more than 64 members.
    /// </summary>
    internal delegate bool HostCheckpointRootDigestFunc(byte[] nativeData,
        out IReadOnlyList<KeyValuePair<string, byte[]>> members, out string refusal);

    /// <summary>
    /// The native capture seam. It declares the native info format the committed
    /// component will carry (the typed admission judges neither the info nor the
    /// positions, but the slot is later materialized and reopened through that
    /// declaration) and refuses a capture whose info does not satisfy it. An
    /// optional managed-target fence is asked before and after the native capture
    /// so a host save cannot capture a world whose exact session, slot, store,
    /// selection generation or native folder changed during the callback.
    /// </summary>
    internal sealed class HostCheckpointNativeCaptureAdapter : IHostCheckpointNativeCapture
    {
        /// <summary>
        /// A live capture always holds the slot's four serialized fields, so it has
        /// the strict shape of native info format 1.
        /// </summary>
        internal const ushort DeclaredInfoFormat = CheckpointNativeMetadata.InfoFormatVersion1;

        private readonly HostCheckpointNativeCaptureFunc capture;
        private readonly Func<byte[], string> infoRefusal;
        private readonly Func<DateTime> utcNow;
        private readonly Func<bool> nativeTargetIsCurrent;
        private readonly HostCheckpointRootDigestFunc rootDigests;

        internal HostCheckpointNativeCaptureAdapter(HostCheckpointNativeCaptureFunc nativeCapture,
            Func<byte[], string> refuseInfo, Func<DateTime> clock = null,
            Func<bool> nativeTargetIsCurrent = null, HostCheckpointRootDigestFunc rootDigestFunc = null)
        {
            if (nativeCapture == null) throw new ArgumentNullException(nameof(nativeCapture));
            if (refuseInfo == null) throw new ArgumentNullException(nameof(refuseInfo));
            capture = nativeCapture;
            infoRefusal = refuseInfo;
            utcNow = clock ?? (() => DateTime.UtcNow);
            this.nativeTargetIsCurrent = nativeTargetIsCurrent;
            rootDigests = rootDigestFunc;
        }

        public bool TryCapture(HostCheckpointContext context,
            out HostCheckpointNativeCapture result, out string refusal)
        {
            result = null;
            refusal = "the native capture was refused";
            if (context == null) return false;

            // The managed target is fenced on both sides of the native callback:
            // the capture must start and end on the session slot, campaign, store,
            // selection generation and folder the host checkpoint belongs to.
            if (!IsNativeTargetCurrent(nativeTargetIsCurrent))
            {
                refusal = "the managed native target is not current before the capture";
                return false;
            }

            byte[] data;
            byte[] info;
            string slot;
            string reason;
            bool captured;
            try { captured = capture(context, out data, out info, out slot, out reason); }
            catch (Exception)
            {
                refusal = "the native capture threw";
                return false;
            }
            if (!captured)
            {
                if (!string.IsNullOrEmpty(reason)) refusal = reason;
                return false;
            }
            if (!IsNativeTargetCurrent(nativeTargetIsCurrent))
            {
                refusal = "the managed native target changed during the capture";
                return false;
            }

            string infoProblem;
            try { infoProblem = info == null || info.Length == 0 ? "the capture has no slot info" : infoRefusal(info); }
            catch (Exception) { infoProblem = "the slot info could not be checked"; }
            if (!string.IsNullOrEmpty(infoProblem))
            {
                refusal = "the captured slot info is not native info format " +
                    DeclaredInfoFormat + ": " + infoProblem;
                return false;
            }

            // With a digest function the capture carries the canonical root-member set of
            // these exact bytes. A refused digest refuses the capture: a checkpoint cannot be
            // published without the set it must carry (WP-11 S2).
            CheckpointRootDigestSet digestSet = null;
            if (rootDigests != null)
            {
                IReadOnlyList<KeyValuePair<string, byte[]>> members = null;
                string digestRefusal = "the native root digests could not be read";
                bool digested;
                try { digested = rootDigests(data, out members, out digestRefusal); }
                catch (Exception) { digested = false; digestRefusal = "the native root digests threw"; }
                string setRefusal = null;
                if (digested) digested = CheckpointRootDigestSet.TryCreate(members, out digestSet, out setRefusal);
                if (!digested)
                {
                    refusal = "the native root digests were refused: " +
                        (setRefusal ?? digestRefusal);
                    return false;
                }
            }

            string savedAt;
            try { savedAt = utcNow().ToUniversalTime().ToString("O", CultureInfo.InvariantCulture); }
            catch (Exception) { return false; }
            if (!HostCheckpointNativeCapture.TryCreate(data, info, DeclaredInfoFormat, slot,
                    savedAt, digestSet, out result))
            {
                result = null;
                refusal = "the native capture is empty or incomplete";
                return false;
            }
            refusal = string.Empty;
            return true;
        }

        private static bool IsNativeTargetCurrent(Func<bool> targetIsCurrent)
        {
            if (targetIsCurrent == null) return true;
            try { return targetIsCurrent(); }
            catch (Exception) { return false; }
        }
    }

    // --------------------------------------------------------------------------
    // Managed native target

    /// <summary>
    /// The production managed-target source over one session's binding: the exact
    /// catalog root, store identity and selection generation the running campaign's
    /// slot was opened from, the native save folder it lives in, and the
    /// Continue/Fork kind of the operation. TryCapture reads the selection once,
    /// outside the publication lease; IsCurrent is the under-lease recheck and
    /// takes no lease of its own, because the publisher already holds the catalog
    /// lease around the journal. A missing, changed or unreadable record is a
    /// refusal, never a guess.
    /// </summary>
    internal sealed class HostCheckpointNativeTargetSource : IHostCheckpointNativeTargetSource
    {
        private readonly string catalogRoot;
        private readonly Guid campaignId;
        private readonly Guid storeId;
        private readonly ulong selectionGeneration;
        private readonly string nativeFolder;
        private readonly CompleteCheckpointNativeTargetKind kind;
        private readonly Func<string> currentSaveFolder;
        private readonly ICheckpointPublicationFiles files;

        internal HostCheckpointNativeTargetSource(string catalogRoot, Guid campaignId,
            Guid storeId, ulong selectionGeneration, string nativeFolder,
            CompleteCheckpointNativeTargetKind kind, Func<string> currentSaveFolder,
            ICheckpointPublicationFiles files = null)
        {
            this.catalogRoot = catalogRoot;
            this.campaignId = campaignId;
            this.storeId = storeId;
            this.selectionGeneration = selectionGeneration;
            this.nativeFolder = nativeFolder;
            this.kind = kind;
            this.currentSaveFolder = currentSaveFolder;
            this.files = files ?? CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
        }

        public bool TryCapture(out CompleteCheckpointNativeTarget target, out string refusal)
        {
            target = null;
            refusal = "the managed native target could not be read";
            if (string.IsNullOrWhiteSpace(catalogRoot) || string.IsNullOrWhiteSpace(nativeFolder) ||
                campaignId == Guid.Empty || storeId == Guid.Empty ||
                selectionGeneration == 0UL || currentSaveFolder == null || files == null)
                return false;
            if (!TryCurrentFolder(out string folder, out refusal)) return false;
            if (!SameFolder(folder, nativeFolder) ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(catalogRoot, folder))
            {
                refusal = "the native save folder is not the one the campaign was opened from";
                return false;
            }
            if (!TryReadSelection(out refusal)) return false;
            if (!CompleteCheckpointNativeTarget.TryCreate(catalogRoot, storeId,
                    selectionGeneration, nativeFolder, kind, out target))
            {
                refusal = "the managed native target is not supported";
                return false;
            }
            refusal = string.Empty;
            return true;
        }

        public bool IsCurrent(CompleteCheckpointNativeTarget target)
        {
            if (target == null || target.Kind != kind || target.StoreId != storeId ||
                target.SelectionGeneration != selectionGeneration ||
                !string.Equals(target.CatalogRoot, catalogRoot, StringComparison.Ordinal) ||
                !string.Equals(target.NativeFolder, nativeFolder, StringComparison.Ordinal) ||
                files == null) return false;
            if (!TryCurrentFolder(out string folder, out _)) return false;
            if (!SameFolder(folder, target.NativeFolder) ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(target.CatalogRoot,
                    folder)) return false;
            // The publisher holds the catalog publication lease here, so this read
            // takes no lease and repairs nothing. It is the passive target fence.
            return ActiveCampaignSelectionStore.TryReadSelectionReadOnlyUnderLease(
                    target.CatalogRoot, campaignId, files,
                    out ActiveCampaignSelectionRecord selection) && selection != null &&
                selection.StoreId == target.StoreId &&
                selection.Generation == target.SelectionGeneration;
        }

        private bool TryReadSelection(out string refusal)
        {
            refusal = "the campaign is no longer selected at the slot's store and generation";
            return ActiveCampaignSelectionStore.TryReadSelection(catalogRoot, campaignId, files,
                    out ActiveCampaignSelectionRecord selection, out _) && selection != null &&
                selection.StoreId == storeId &&
                selection.Generation == selectionGeneration;
        }

        private bool TryCurrentFolder(out string folder, out string refusal)
        {
            folder = null;
            refusal = "the native save folder is unavailable";
            try { folder = currentSaveFolder(); }
            catch (Exception) { return false; }
            if (string.IsNullOrWhiteSpace(folder)) return false;
            refusal = string.Empty;
            return true;
        }

        private static bool SameFolder(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            try
            {
                return string.Equals(
                    Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar),
                    StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }
    }

    // --------------------------------------------------------------------------
    // Receipts

    /// <summary>
    /// Whether the campaign has an actor-operation interval anywhere in the real
    /// interval store (an anchor, its storage, or a birth in progress). It reads the
    /// store and never changes it.
    /// </summary>
    internal delegate bool HostCheckpointIntervalProbe(HostCheckpointContext context,
        out bool hasInterval, out string refusal);

    /// <summary>
    /// Closes the mutation-receipts interval of a plain save: the +1 character
    /// receipts and nothing else. That is right only when no operation could have been
    /// recorded, so the interval store must prove the campaign has no interval at all;
    /// a campaign that has one is refused, because closing it empty would strand the
    /// operations it holds. Scoped records stay Character-only: nothing is written.
    /// </summary>
    internal sealed class HostCheckpointIntervalReceipts : IHostCheckpointReceipts
    {
        private readonly HostCheckpointIntervalProbe probe;

        internal HostCheckpointIntervalReceipts(HostCheckpointIntervalProbe intervalProbe)
        {
            if (intervalProbe == null) throw new ArgumentNullException(nameof(intervalProbe));
            probe = intervalProbe;
        }

        public bool TryClose(HostCheckpointContext context, CampaignLineage lineage,
            IReadOnlyList<MutationReceiptParticipantRevision> participants,
            out MutationReceipts receipts, out string refusal)
        {
            receipts = null;
            refusal = "the mutation receipts could not be closed";
            if (context == null || lineage == null || participants == null) return false;

            bool hasInterval;
            string reason;
            bool probed;
            try { probed = probe(context, out hasInterval, out reason); }
            catch (Exception)
            {
                refusal = "the interval store could not be read";
                return false;
            }
            if (!probed)
            {
                if (!string.IsNullOrEmpty(reason)) refusal = reason;
                return false;
            }
            if (hasInterval)
            {
                refusal = "an actor-operation interval exists for this campaign; closing it empty " +
                    "would strand its operations, and no interval closer is wired yet";
                return false;
            }

            if (!MutationReceipts.TryCreateClosedInterval(context.ParentHead, lineage,
                    participants, ActorOperationJournal.CreateEmpty(),
                    ActorOperationTerminalReceiptSet.CreateEmpty(), out receipts,
                    out MutationReceiptsFailure failure))
            {
                receipts = null;
                refusal = "the receipts interval was refused: " + failure;
                return false;
            }
            refusal = string.Empty;
            return true;
        }
    }

    // --------------------------------------------------------------------------
    // Materializer

    /// <summary>
    /// Re-materializes the campaign's managed native slot from an already committed
    /// head and reports the head the slot now holds. It is the game-port over the
    /// materialization store; it needs no session fence, because a committed head is
    /// never withdrawn and the store binds the write to the exact selection and head
    /// under its own leases.
    /// </summary>
    internal delegate bool HostCheckpointSlotWriter(CampaignRevisionReference publishedHead,
        out CampaignRevisionReference materializedHead, out string basename, out string refusal);

    internal sealed class HostCheckpointSlotMaterializer : IHostCheckpointMaterializer
    {
        private readonly HostCheckpointSlotWriter writer;

        internal HostCheckpointSlotMaterializer(HostCheckpointSlotWriter slotWriter)
        {
            if (slotWriter == null) throw new ArgumentNullException(nameof(slotWriter));
            writer = slotWriter;
        }

        public bool TryMaterialize(CampaignRevisionReference publishedHead,
            out HostCheckpointMaterialization record, out string refusal)
        {
            record = null;
            refusal = "the native slot could not be written";
            if (publishedHead == null) return false;
            try
            {
                if (!writer(publishedHead, out CampaignRevisionReference head, out string basename,
                        out string reason))
                {
                    if (!string.IsNullOrEmpty(reason)) refusal = reason;
                    return false;
                }
                if (head == null || string.IsNullOrEmpty(basename)) return false;
                record = new HostCheckpointMaterialization(head, basename);
                refusal = string.Empty;
                return true;
            }
            catch (Exception)
            {
                record = null;
                refusal = "the native slot writer threw";
                return false;
            }
        }
    }
}
