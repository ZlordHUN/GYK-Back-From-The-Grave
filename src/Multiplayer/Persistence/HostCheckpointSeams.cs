using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// One immutable reading of the authenticated, admitted active actors of the
    /// accepted session: the exact session, the host, whether this process is that
    /// host, and the active roster (unique, nonzero, ascending, containing the host,
    /// at most the supported four players). A lobby member list or a roster a request
    /// claims is not a census; only actors the session has authenticated and admitted
    /// belong here. The reading is a value: it never follows the session afterwards.
    /// </summary>
    internal sealed class HostCheckpointCensus
    {
        private readonly ulong[] roster;

        private HostCheckpointCensus(Guid acceptedSessionId, ulong hostSteamId,
            ulong localActorSteamId, bool localIsHost, ulong[] ownedRoster)
        {
            AcceptedSessionId = acceptedSessionId;
            HostSteamId = hostSteamId;
            LocalActorSteamId = localActorSteamId;
            LocalIsHost = localIsHost;
            roster = ownedRoster;
        }

        internal Guid AcceptedSessionId { get; }
        internal ulong HostSteamId { get; }
        internal ulong LocalActorSteamId { get; }
        internal bool LocalIsHost { get; }
        internal int RosterCount => roster.Length;

        internal ulong GetRosterMember(int index)
        {
            if (index < 0 || index >= roster.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return roster[index];
        }

        internal bool ContainsActor(ulong steamId)
            => steamId != 0UL && Array.BinarySearch(roster, steamId) >= 0;

        /// <summary>The ascending position of an active actor, or -1.</summary>
        internal int IndexOfActor(ulong steamId)
        {
            if (steamId == 0UL) return -1;
            int index = Array.BinarySearch(roster, steamId);
            return index >= 0 ? index : -1;
        }

        internal bool SameRoster(HostCheckpointCensus other)
        {
            if (other == null || other.roster.Length != roster.Length) return false;
            for (int i = 0; i < roster.Length; i++)
                if (roster[i] != other.roster[i]) return false;
            return true;
        }

        internal ulong[] CopyRoster() => (ulong[])roster.Clone();

        internal static bool TryCreate(Guid acceptedSessionId, ulong hostSteamId,
            ulong localActorSteamId, bool localIsHost, IList<ulong> activeRoster,
            out HostCheckpointCensus census)
        {
            census = null;
            if (acceptedSessionId == Guid.Empty || hostSteamId == 0UL ||
                localActorSteamId == 0UL || activeRoster == null) return false;
            int count;
            ulong[] copy;
            try
            {
                count = activeRoster.Count;
                if (count < 1 || count > CheckpointManifest.MaxActivePlayers) return false;
                copy = new ulong[count];
                for (int i = 0; i < count; i++) copy[i] = activeRoster[i];
            }
            catch (Exception)
            {
                return false;
            }
            Array.Sort(copy);
            bool hasHost = false;
            for (int i = 0; i < copy.Length; i++)
            {
                if (copy[i] == 0UL || i > 0 && copy[i] == copy[i - 1]) return false;
                if (copy[i] == hostSteamId) hasHost = true;
            }
            if (!hasHost) return false;
            census = new HostCheckpointCensus(acceptedSessionId, hostSteamId,
                localActorSteamId, localIsHost, copy);
            return true;
        }
    }

    /// <summary>
    /// Reads the authenticated admitted actors now. It must be a passive in-memory
    /// read: it runs inside the stopped-save cut's currentness fence and inside the
    /// publisher's fence under the publication lease, so it takes no lease, reads no
    /// store and mutates no session state. A false result means no trustworthy
    /// census exists, which is never the same as an empty one.
    /// </summary>
    internal interface IHostCheckpointCensus
    {
        bool TryRead(out HostCheckpointCensus census);
    }

    /// <summary>
    /// The campaign head the active session believes is current. It may read the
    /// store and so may take the publication lease; the coordinator therefore never
    /// asks it from inside a fence that runs under that lease.
    /// </summary>
    internal interface IHostCheckpointLiveHead
    {
        bool TryRead(out CampaignRevisionReference head);
    }

    /// <summary>
    /// The exact committed parent checkpoint: its manifest and, by owner, the exact
    /// bytes of each retained character record. The coordinator copies what it needs
    /// and disposes this before it captures anything.
    /// </summary>
    internal interface IHostCheckpointParent : IDisposable
    {
        CheckpointManifest Manifest { get; }
        bool TryReadCharacterRecord(ulong steamId, out byte[] encodedRecord);
    }

    internal interface IHostCheckpointParentSource
    {
        bool TryOpen(CampaignRevisionReference exactHead, out IHostCheckpointParent parent,
            out string refusal);
    }

    /// <summary>
    /// Everything one seam call is told about the attempt it belongs to. The fence is
    /// passive and reports false once the census, the accepted session or the host no
    /// longer matches the cut, or once the attempt is aborted or replaced.
    /// </summary>
    internal sealed class HostCheckpointContext
    {
        internal HostCheckpointContext(HostCheckpointCensus census,
            CampaignRevisionReference parentHead, Guid operationId, Func<bool> isCurrent,
            CampaignGrantTip grantTip = null)
        {
            Census = census;
            ParentHead = parentHead;
            OperationId = operationId;
            IsCurrent = isCurrent;
            GrantTip = grantTip;
        }

        internal HostCheckpointCensus Census { get; }
        internal CampaignRevisionReference ParentHead { get; }
        internal Guid CampaignId => ParentHead.CampaignId;
        internal Guid OperationId { get; }
        internal Func<bool> IsCurrent { get; }

        /// <summary>
        /// The one exact grant tip of the parent head this attempt reads, once, before any
        /// record is prepared. Every member's grant receipts and artifact rows are derived
        /// from, or validated against, this tip, and the composed candidate carries this
        /// same tip. Null only for a caller that has no attempt tip (the fork path), where
        /// a source that needs it must refuse rather than read its own.
        /// </summary>
        internal CampaignGrantTip GrantTip { get; }
    }

    /// <summary>
    /// A request for one active member's fresh prepared record. The record must be
    /// that member's own, at <see cref="ExpectedRevision"/>: the parent's revision
    /// plus one, or revision one for a member the parent does not carry.
    /// </summary>
    internal sealed class HostCheckpointMemberQuery
    {
        private readonly byte[] parentRecordBytes;

        internal HostCheckpointMemberQuery(HostCheckpointContext context, ulong actorSteamId,
            CheckpointCharacterReference parentRecord, ulong expectedRevision,
            byte[] parentRecordBytes = null)
        {
            Context = context;
            ActorSteamId = actorSteamId;
            ParentRecord = parentRecord;
            ExpectedRevision = expectedRevision;
            this.parentRecordBytes = parentRecordBytes == null
                ? null : (byte[])parentRecordBytes.Clone();
        }

        internal HostCheckpointContext Context { get; }
        internal ulong ActorSteamId { get; }

        /// <summary>The member's record in the parent; null for a new enrollment.</summary>
        internal CheckpointCharacterReference ParentRecord { get; }

        internal ulong ExpectedRevision { get; }

        /// <summary>
        /// A copy of the exact encoded record the parent holds for this member, read
        /// from the verified parent and proven to be the record its descriptor names;
        /// null for a new enrollment or when the parent could not supply it. A source
        /// that must carry what the member already received reads it from here.
        /// </summary>
        internal byte[] CopyParentRecord()
            => parentRecordBytes == null ? null : (byte[])parentRecordBytes.Clone();
    }

    /// <summary>
    /// How a member's fresh record reaches the host is deliberately hidden here. A
    /// roster of one asks the host's own profile; a larger roster will ask whatever
    /// carries the other members' records. The coordinator trusts nothing it is
    /// given: the owner, the revision and the cut's freshness rule are all checked.
    /// </summary>
    internal interface IHostCheckpointMemberRecords
    {
        bool TryPrepare(HostCheckpointMemberQuery query, out byte[] encodedRecord,
            out string refusal);
    }

    /// <summary>
    /// The detached output of one host native capture. It is byte custody only, the
    /// same as <c>CheckpointNativeCapture</c>: no manifest, no stage, no claim.
    /// </summary>
    internal sealed class HostCheckpointNativeCapture
    {
        private readonly byte[] data;
        private readonly byte[] info;
        private readonly CheckpointRootDigestSet rootDigests;

        private HostCheckpointNativeCapture(byte[] ownedData, byte[] ownedInfo,
            ushort infoFormatVersion, string diagnosticSlot, string savedAtUtc,
            CheckpointRootDigestSet ownedRootDigests)
        {
            data = ownedData;
            info = ownedInfo;
            InfoFormatVersion = infoFormatVersion;
            DiagnosticSlot = diagnosticSlot;
            SavedAtUtc = savedAtUtc;
            rootDigests = ownedRootDigests;
        }

        /// <summary>The root-member digest set of the captured data, or null when none was read.</summary>
        internal CheckpointRootDigestSet RootMemberDigests => rootDigests;

        internal ushort InfoFormatVersion { get; }

        /// <summary>The native slot name the positions component records.</summary>
        internal string DiagnosticSlot { get; }

        /// <summary>The capture time, pinned once, as a canonical UTC "O" timestamp.</summary>
        internal string SavedAtUtc { get; }

        internal byte[] CopyData() => (byte[])data.Clone();
        internal byte[] CopyInfo() => (byte[])info.Clone();

        internal static bool TryCreate(byte[] nativeData, byte[] nativeInfo,
            ushort infoFormatVersion, string diagnosticSlot, string savedAtUtc,
            out HostCheckpointNativeCapture capture)
            => TryCreate(nativeData, nativeInfo, infoFormatVersion, diagnosticSlot, savedAtUtc,
                null, out capture);

        internal static bool TryCreate(byte[] nativeData, byte[] nativeInfo,
            ushort infoFormatVersion, string diagnosticSlot, string savedAtUtc,
            CheckpointRootDigestSet rootDigests, out HostCheckpointNativeCapture capture)
        {
            capture = null;
            if (nativeData == null || nativeData.Length == 0 || nativeInfo == null ||
                nativeInfo.Length == 0 || infoFormatVersion == 0 ||
                string.IsNullOrEmpty(diagnosticSlot) || string.IsNullOrEmpty(savedAtUtc))
                return false;
            capture = new HostCheckpointNativeCapture((byte[])nativeData.Clone(),
                (byte[])nativeInfo.Clone(), infoFormatVersion, diagnosticSlot, savedAtUtc,
                rootDigests);
            return true;
        }
    }

    /// <summary>
    /// Captures the host's native serializer output to detached bytes while the cut
    /// is open and the coordinator owns the cut's writer scope. A production adapter
    /// is a port over <c>CheckpointNativeCapture.TryCaptureHost</c>. It writes no
    /// native file; the context's fence lets it revalidate around native effects.
    /// </summary>
    internal interface IHostCheckpointNativeCapture
    {
        bool TryCapture(HostCheckpointContext context, out HostCheckpointNativeCapture capture,
            out string refusal);
    }

    /// <summary>
    /// Reads the exact pending grant tip of the parent head under the publication lease.
    /// One attempt asks twice, always as a call between stages and never from a fence:
    /// once after the reservation and before any record is prepared, and once more
    /// after the last callback-capable stage before the candidate is composed.
    /// </summary>
    internal interface IHostCheckpointGrantTips
    {
        bool TryRead(CampaignRevisionReference exactHead, out CampaignGrantTip tip,
            out string refusal);
    }

    /// <summary>
    /// Closes the mutation-receipts interval of the stopped save for exactly these
    /// participants, over the exact parent. A plain save writes the +1 character
    /// receipts; the seam owns what the actor-operation journal says happened.
    /// </summary>
    internal interface IHostCheckpointReceipts
    {
        bool TryClose(HostCheckpointContext context, CampaignLineage lineage,
            IReadOnlyList<MutationReceiptParticipantRevision> participants,
            out MutationReceipts receipts, out string refusal);
    }

    /// <summary>
    /// Builds the native positions component from the exact retained capsule set. It
    /// has the shape of <c>JoinerProfileManager.TryBuildCheckpointCharacterPositions</c>,
    /// which production binds here.
    /// </summary>
    internal delegate bool HostCheckpointPositionsBuilder(string diagnosticSlot,
        string pinnedSavedAtUtc, IList<CheckpointCharacterReference> expectedCharacters,
        IList<byte[]> frozenCapsules, IList<ulong> activeRoster, ulong hostSteamId,
        Func<bool> isCurrent, out CheckpointCharacterPositions positions,
        out CheckpointCharacterPositionsFailure failure);

    /// <summary>The typed publisher route, with its store root and evidence supplied by the coordinator.</summary>
    internal interface IHostCheckpointPublisher
    {
        CompleteCheckpointPublicationOutcome TryPublish(string storeRoot,
            CompleteCheckpointCandidate candidate, CheckpointManifest exactParentManifest,
            Guid operationId, CompleteCheckpointPublicationEvidence evidence);
    }

    /// <summary>
    /// The managed native target a host checkpoint is prepared for. The coordinator
    /// captures it after the cut seals and before the publisher runs, then binds it
    /// into the publication evidence. TryCapture may take a bounded store lease;
    /// IsCurrent is asked again under the publication lease immediately before the
    /// journal and must be passive: it takes no lease and changes nothing. Both
    /// report a refusal by returning false, never by throwing.
    /// </summary>
    internal interface IHostCheckpointNativeTargetSource
    {
        bool TryCapture(out CompleteCheckpointNativeTarget target, out string refusal);
        bool IsCurrent(CompleteCheckpointNativeTarget target);
    }

    /// <summary>
    /// The durable record that a published head's native slot was materialized: the
    /// exact head that was materialized and the slot it was written to.
    /// </summary>
    internal sealed class HostCheckpointMaterialization
    {
        internal HostCheckpointMaterialization(CampaignRevisionReference sourceHead,
            string basename)
        {
            SourceHead = sourceHead;
            Basename = basename;
        }

        internal CampaignRevisionReference SourceHead { get; }
        internal string Basename { get; }
    }

    /// <summary>
    /// Materializes the managed native slot of an already committed head. A committed
    /// head is never withdrawn, so the coordinator retries this until it succeeds or
    /// the head is superseded; it is not asked for a session fence on purpose.
    /// </summary>
    internal interface IHostCheckpointMaterializer
    {
        bool TryMaterialize(CampaignRevisionReference publishedHead,
            out HostCheckpointMaterialization record, out string refusal);
    }

    /// <summary>
    /// Every seam the coordinator is built from. Nothing here names a Unity, Steam or
    /// native type, so a game-bound adapter plugs in without the coordinator knowing.
    /// </summary>
    internal sealed class HostCheckpointSeams
    {
        internal IHostCheckpointCensus Census { get; set; }
        internal IHostCheckpointLiveHead LiveHead { get; set; }
        internal IHostCheckpointParentSource Parents { get; set; }
        internal IHostCheckpointMemberRecords Records { get; set; }
        internal IHostCheckpointNativeCapture Capture { get; set; }
        internal IHostCheckpointGrantTips GrantTips { get; set; }
        internal IHostCheckpointReceipts Receipts { get; set; }
        internal HostCheckpointPositionsBuilder Positions { get; set; }
        internal ICompleteCheckpointTypedAdmission Admission { get; set; }
        internal IHostCheckpointPublisher Publisher { get; set; }
        internal IHostCheckpointNativeTargetSource PublicationTarget { get; set; }
        internal IHostCheckpointMaterializer Materializer { get; set; }
        internal ICheckpointMaterializationIntentOwner MaterializationIntent { get; set; }

        // A save published as a separate new campaign (HostCheckpointRequest.NewCampaignId). All
        // three are optional: without them such a request is refused and nothing else changes.
        internal ICampaignForkPublisher NewCampaignPublisher { get; set; }
        internal ICampaignForkInstaller NewCampaignInstaller { get; set; }
        internal ICheckpointMaterializationIntentOwner NewCampaignMaterializationIntent { get; set; }

        internal bool CanSaveAsNewCampaign =>
            NewCampaignPublisher != null && NewCampaignInstaller != null;

        internal bool IsComplete => Census != null && LiveHead != null && Parents != null &&
            Records != null && Capture != null && GrantTips != null && Receipts != null &&
            Positions != null && Admission != null && Publisher != null &&
            Materializer != null;

        internal HostCheckpointSeams Copy() => new HostCheckpointSeams
        {
            Census = Census,
            LiveHead = LiveHead,
            Parents = Parents,
            Records = Records,
            Capture = Capture,
            GrantTips = GrantTips,
            Receipts = Receipts,
            Positions = Positions,
            Admission = Admission,
            Publisher = Publisher,
            PublicationTarget = PublicationTarget,
            Materializer = Materializer,
            MaterializationIntent = MaterializationIntent,
            NewCampaignPublisher = NewCampaignPublisher,
            NewCampaignInstaller = NewCampaignInstaller,
            NewCampaignMaterializationIntent = NewCampaignMaterializationIntent
        };
    }

    /// <summary>
    /// The standard parent source over a publication store root: it reopens the exact
    /// committed head through the full verifier (framing, manifest, every component
    /// digest) and reads retained character records from that verified container.
    /// </summary>
    internal sealed class StoreHostCheckpointParentSource : IHostCheckpointParentSource
    {
        private readonly string storeRoot;

        internal StoreHostCheckpointParentSource(string root)
        {
            storeRoot = root;
        }

        public bool TryOpen(CampaignRevisionReference exactHead,
            out IHostCheckpointParent parent, out string refusal)
        {
            parent = null;
            refusal = "the parent checkpoint could not be reopened";
            if (exactHead == null) return false;
            if (!CheckpointPublicationStore.TryOpenCommitted(storeRoot, exactHead,
                    out CheckpointCommittedSnapshot snapshot,
                    out CheckpointPublicationFailure failure) || snapshot == null)
            {
                refusal = "the parent checkpoint could not be reopened: " + failure;
                return false;
            }
            parent = new Parent(snapshot);
            refusal = string.Empty;
            return true;
        }

        private sealed class Parent : IHostCheckpointParent
        {
            private readonly CheckpointCommittedSnapshot snapshot;

            internal Parent(CheckpointCommittedSnapshot opened)
            {
                snapshot = opened;
            }

            public CheckpointManifest Manifest => snapshot.Manifest;

            public bool TryReadCharacterRecord(ulong steamId, out byte[] encodedRecord)
            {
                encodedRecord = null;
                if (!snapshot.Manifest.TryGetCharacter(steamId,
                        out CheckpointCharacterReference descriptor) ||
                    descriptor.State.ByteLength == 0UL ||
                    descriptor.State.ByteLength > CheckpointManifest.MaxCharacterBytes)
                    return false;
                try
                {
                    using (Stream input = snapshot.OpenCharacterRead(steamId))
                    {
                        var bytes = new byte[(int)descriptor.State.ByteLength];
                        int offset = 0;
                        while (offset < bytes.Length)
                        {
                            int read = input.Read(bytes, offset, bytes.Length - offset);
                            if (read <= 0) return false;
                            offset += read;
                        }
                        if (input.ReadByte() != -1) return false;
                        encodedRecord = bytes;
                        return true;
                    }
                }
                catch (Exception)
                {
                    encodedRecord = null;
                    return false;
                }
            }

            public void Dispose() => snapshot.Dispose();
        }
    }

    /// <summary>The standard grant-tip source: the durable append chain of the exact head, read under the publication lease.</summary>
    internal sealed class StoreHostCheckpointGrantTips : IHostCheckpointGrantTips
    {
        private readonly string storeRoot;

        internal StoreHostCheckpointGrantTips(string root)
        {
            storeRoot = root;
        }

        public bool TryRead(CampaignRevisionReference exactHead, out CampaignGrantTip tip,
            out string refusal)
        {
            refusal = string.Empty;
            if (CampaignGrantAppendStore.TryReadTip(storeRoot, exactHead, out tip,
                    out CampaignGrantAppendFailure failure) && tip != null)
                return true;
            tip = null;
            refusal = "the grant tip could not be read: " + failure;
            return false;
        }
    }

    /// <summary>
    /// The standard publisher: the composed publisher's typed route, the only route
    /// production may use. The sealed cut, the typed admission and the authority fence
    /// travel in the evidence the coordinator builds.
    /// </summary>
    internal sealed class TypedHostCheckpointPublisher : IHostCheckpointPublisher
    {
        public CompleteCheckpointPublicationOutcome TryPublish(string storeRoot,
            CompleteCheckpointCandidate candidate, CheckpointManifest exactParentManifest,
            Guid operationId, CompleteCheckpointPublicationEvidence evidence)
            => CompleteCheckpointPublisher.TryPublishTyped(storeRoot, candidate,
                exactParentManifest, operationId, evidence);
    }
}
