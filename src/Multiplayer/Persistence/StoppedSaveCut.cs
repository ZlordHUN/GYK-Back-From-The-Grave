using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Closed reasons a stopped-save cut refused an operation.</summary>
    public enum StoppedSaveCutFailure : byte
    {
        None,
        InvalidInput,
        InvalidCampaign,
        InvalidHead,
        HeadMismatch,
        InvalidSession,
        InvalidActor,
        HostRequired,
        InvalidRoster,
        DuplicateActor,
        ActorNotInRoster,
        InvalidRecord,
        RecordNotFresh,
        DuplicateRecord,
        CutClosed,
        CutAborted,
        CutInProgress,
        IncompleteCut,
        SessionChanged
    }

    /// <summary>
    /// The immutable evidence one sealed cut produced: the exact active roster,
    /// the exact parent head, the accepted session, each active member's fresh
    /// character reference, and the exact parent records of every enrolled
    /// character absent from this cut. A complete checkpoint must carry every one
    /// of those absent records verbatim; the publisher binds them to this seal.
    /// </summary>
    public sealed class StoppedSaveCutSealed
    {
        private readonly ulong[] roster;
        private readonly CheckpointCharacterReference[] records;
        private readonly CheckpointCharacterReference[] absent;

        internal StoppedSaveCutSealed(Guid campaignId,
            CampaignRevisionReference parentHead, Guid acceptedSessionId,
            ulong hostSteamId, ulong[] ownedRoster,
            CheckpointCharacterReference[] ownedRecords,
            CheckpointCharacterReference[] ownedAbsent = null)
        {
            CampaignId = campaignId;
            ParentHead = parentHead;
            AcceptedSessionId = acceptedSessionId;
            HostSteamId = hostSteamId;
            roster = ownedRoster;
            records = ownedRecords;
            absent = ownedAbsent ?? new CheckpointCharacterReference[0];
        }

        public Guid CampaignId { get; }
        public CampaignRevisionReference ParentHead { get; }
        public Guid AcceptedSessionId { get; }
        public ulong HostSteamId { get; }

        public int RosterCount => roster.Length;
        public ulong GetRosterMember(int index)
        {
            if (index < 0 || index >= roster.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return roster[index];
        }

        public int RecordCount => records.Length;
        public CheckpointCharacterReference GetRecord(int index)
        {
            if (index < 0 || index >= records.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return records[index];
        }

        public bool TryGetRecord(ulong steamId,
            out CheckpointCharacterReference record)
        {
            for (int i = 0; i < records.Length; i++)
            {
                if (records[i].SteamId == steamId)
                {
                    record = records[i];
                    return true;
                }
            }
            record = null;
            return false;
        }

        public int AbsentRecordCount => absent.Length;

        public CheckpointCharacterReference GetAbsentRecord(int index)
        {
            if (index < 0 || index >= absent.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return absent[index];
        }

        public bool TryGetAbsentRecord(ulong steamId,
            out CheckpointCharacterReference record)
        {
            for (int i = 0; i < absent.Length; i++)
            {
                if (absent[i].SteamId == steamId)
                {
                    record = absent[i];
                    return true;
                }
            }
            record = null;
            return false;
        }
    }

    /// <summary>
    /// One stopped-save cut. The host opens it against an exact committed head
    /// and an exact active roster, records each active member's fresh character
    /// reference, and seals it only when every member has produced one.
    /// <para>
    /// This owns ordering and evidence only. It does not capture native state,
    /// authenticate a peer, publish a checkpoint or decide whether an absent
    /// enrolled character is carried. The caller supplies the authenticated
    /// session, the roster it censused, and readers for the current head, host
    /// and liveness; it must revalidate them again at the publication boundary.
    /// The currentness callback is the final passive session fence and must not
    /// mutate session, host or head authority while returning its result.
    /// A cut is an attempt, so an abort releases it without fabricating records,
    /// and a partial native mutation is never treated as atomicity.
    /// </para>
    /// </summary>
    public sealed class StoppedSaveCut
    {
        /// <summary>Matches the supported two-to-four-player campaign topology.</summary>
        public const int MaximumActivePlayers = CheckpointManifest.MaxActivePlayers;

        private readonly Guid campaignId;
        private readonly CampaignRevisionReference parentHead;
        private readonly Guid acceptedSessionId;
        private readonly ulong hostSteamId;
        private readonly ulong localActorSteamId;
        private readonly HashSet<ulong> roster;
        private readonly Dictionary<ulong, CheckpointCharacterReference> records;
        private readonly CheckpointManifest parentManifest;
        private readonly Func<bool> isCurrent;
        private readonly Func<CampaignRevisionReference> currentHead;
        private readonly Func<ulong> currentHostSteamId;
        private bool sealedCut;
        private bool aborted;
        private bool checkingCurrent;

        private StoppedSaveCut(Guid ownedCampaignId,
            CampaignRevisionReference ownedParentHead, Guid ownedSessionId,
            ulong ownedHostSteamId, ulong ownedLocalActorSteamId,
            HashSet<ulong> ownedRoster, CheckpointManifest ownedParentManifest,
            Func<bool> ownedIsCurrent,
            Func<CampaignRevisionReference> ownedCurrentHead,
            Func<ulong> ownedCurrentHostSteamId)
        {
            campaignId = ownedCampaignId;
            parentHead = ownedParentHead;
            acceptedSessionId = ownedSessionId;
            hostSteamId = ownedHostSteamId;
            localActorSteamId = ownedLocalActorSteamId;
            roster = ownedRoster;
            records = new Dictionary<ulong, CheckpointCharacterReference>();
            parentManifest = ownedParentManifest;
            isCurrent = ownedIsCurrent;
            currentHead = ownedCurrentHead;
            currentHostSteamId = ownedCurrentHostSteamId;
        }

        public Guid CampaignId => campaignId;
        public CampaignRevisionReference ParentHead => parentHead;
        public Guid AcceptedSessionId => acceptedSessionId;
        public ulong HostSteamId => hostSteamId;
        public ulong LocalActorSteamId => localActorSteamId;
        public int RosterCount => roster.Count;
        public int RecordCount => records.Count;
        public bool IsSealed => sealedCut;
        public bool IsAborted => aborted;

        /// <summary>
        /// Opens one cut. Only the authenticated host may open it; the roster must
        /// be the exact censused active set, contain the host, and fit the
        /// supported topology. The acknowledged head, host and liveness must all
        /// still be current, otherwise the cut does not exist. The acknowledged
        /// parent's manifest is required and must be that head's own manifest;
        /// it is what makes every recorded member's revision checkable as fresh.
        /// </summary>
        public static bool TryOpen(Guid campaignId,
            CampaignRevisionReference expectedHead, CheckpointManifest parentManifest,
            ulong hostSteamId, ulong localActorSteamId, bool localIsHost,
            Guid acceptedSessionId, IReadOnlyList<ulong> activeRoster,
            Func<bool> isCurrent, Func<CampaignRevisionReference> currentHead,
            Func<ulong> currentHostSteamId,
            out StoppedSaveCut cut, out StoppedSaveCutFailure failure)
        {
            cut = null;
            failure = StoppedSaveCutFailure.InvalidInput;
            if (expectedHead == null || activeRoster == null ||
                isCurrent == null || currentHead == null ||
                currentHostSteamId == null)
                return false;

            failure = StoppedSaveCutFailure.InvalidCampaign;
            if (campaignId == Guid.Empty) return false;

            failure = StoppedSaveCutFailure.InvalidHead;
            if (expectedHead.CampaignId != campaignId || parentManifest == null ||
                !CheckpointManifestCodec.TryGetReference(parentManifest,
                    out CampaignRevisionReference manifestReference, out _) ||
                !expectedHead.Equals(manifestReference))
                return false;

            failure = StoppedSaveCutFailure.InvalidActor;
            if (hostSteamId == 0UL || localActorSteamId == 0UL) return false;

            failure = StoppedSaveCutFailure.HostRequired;
            if (!localIsHost || localActorSteamId != hostSteamId) return false;

            failure = StoppedSaveCutFailure.InvalidSession;
            if (acceptedSessionId == Guid.Empty) return false;

            failure = StoppedSaveCutFailure.InvalidRoster;
            if (activeRoster.Count < 1 ||
                activeRoster.Count > MaximumActivePlayers)
                return false;

            var ownedRoster = new HashSet<ulong>();
            for (int i = 0; i < activeRoster.Count; i++)
            {
                ulong actor = activeRoster[i];
                failure = StoppedSaveCutFailure.InvalidActor;
                if (actor == 0UL) return false;
                failure = StoppedSaveCutFailure.DuplicateActor;
                if (!ownedRoster.Add(actor)) return false;
            }
            failure = StoppedSaveCutFailure.InvalidRoster;
            if (!ownedRoster.Contains(hostSteamId)) return false;

            var candidate = new StoppedSaveCut(campaignId, expectedHead,
                acceptedSessionId, hostSteamId, localActorSteamId, ownedRoster,
                parentManifest, isCurrent, currentHead, currentHostSteamId);
            failure = StoppedSaveCutFailure.SessionChanged;
            if (!candidate.EnsureCurrent(out failure)) return false;

            failure = StoppedSaveCutFailure.CutInProgress;
            if (!SaveCutWriterGate.TryActivate(candidate)) return false;

            cut = candidate;
            failure = StoppedSaveCutFailure.None;
            return true;
        }

        /// <summary>
        /// Records one active member's fresh character reference. A member may
        /// appear once, must be on the censused roster, and the cut must still be
        /// current; a replaced session or head refuses before the record is kept.
        /// Against a parent manifest, an existing member must advance its revision
        /// and a newly enrolled member must start at revision one, so a copied or
        /// stale record cannot be sealed as this save's evidence.
        /// </summary>
        public bool TryRecordMember(CheckpointCharacterReference record,
            out StoppedSaveCutFailure failure)
        {
            failure = ClosedFailure();
            if (sealedCut || aborted) return false;
            failure = StoppedSaveCutFailure.InvalidRecord;
            if (record == null) return false;
            failure = StoppedSaveCutFailure.SessionChanged;
            if (!EnsureCurrent(out failure)) return false;
            failure = StoppedSaveCutFailure.ActorNotInRoster;
            if (!roster.Contains(record.SteamId)) return false;
            failure = StoppedSaveCutFailure.DuplicateRecord;
            if (records.ContainsKey(record.SteamId)) return false;

            CheckpointCharacterReference parentRecord = null;
            bool hasParent = parentManifest != null &&
                parentManifest.TryGetCharacter(record.SteamId,
                    out parentRecord);
            failure = StoppedSaveCutFailure.RecordNotFresh;
            if (hasParent)
            {
                if (parentRecord == null ||
                    record.Revision <= parentRecord.Revision)
                    return false;
            }
            else if (record.Revision != 1UL)
            {
                // A character absent from the parent can only be a new
                // enrollment, whose first authored revision is one.
                return false;
            }

            records.Add(record.SteamId, record);
            failure = StoppedSaveCutFailure.None;
            return true;
        }

        /// <summary>
        /// Seals the cut when every active member has a fresh record. The seal is
        /// immutable evidence; it is not publication authority, and the caller
        /// must revalidate the session and head again at its publication boundary.
        /// </summary>
        public bool TrySeal(out StoppedSaveCutSealed seal,
            out StoppedSaveCutFailure failure)
        {
            seal = null;
            failure = ClosedFailure();
            if (sealedCut || aborted) return false;
            failure = StoppedSaveCutFailure.SessionChanged;
            if (!EnsureCurrent(out failure)) return false;
            failure = StoppedSaveCutFailure.IncompleteCut;
            if (records.Count != roster.Count) return false;

            var frozenRoster = new ulong[roster.Count];
            roster.CopyTo(frozenRoster);
            Array.Sort(frozenRoster);
            var frozenRecords = new CheckpointCharacterReference[roster.Count];
            for (int i = 0; i < frozenRoster.Length; i++)
            {
                if (!records.TryGetValue(frozenRoster[i],
                        out CheckpointCharacterReference record) || record == null)
                {
                    failure = StoppedSaveCutFailure.IncompleteCut;
                    return false;
                }
                frozenRecords[i] = record;
            }

            // The absent half of the checkpoint is frozen here too: every parent
            // character the census did not include is carried verbatim by the
            // complete candidate, and the publisher binds it to this seal.
            var frozenAbsent = new List<CheckpointCharacterReference>();
            if (parentManifest != null)
                for (int i = 0; i < parentManifest.CharacterCount; i++)
                {
                    CheckpointCharacterReference descriptor = parentManifest.GetCharacter(i);
                    if (descriptor != null && !roster.Contains(descriptor.SteamId))
                        frozenAbsent.Add(descriptor);
                }
            frozenAbsent.Sort((left, right) => left.SteamId.CompareTo(right.SteamId));

            sealedCut = true;
            SaveCutWriterGate.Release(this);
            seal = new StoppedSaveCutSealed(campaignId, parentHead,
                acceptedSessionId, hostSteamId, frozenRoster, frozenRecords,
                frozenAbsent.ToArray());
            failure = StoppedSaveCutFailure.None;
            return true;
        }

        /// <summary>
        /// Releases the attempt without a seal. Repeating an abort is an
        /// idempotent success; a sealed cut cannot be aborted.
        /// </summary>
        public bool TryAbort(out StoppedSaveCutFailure failure)
        {
            failure = sealedCut ? StoppedSaveCutFailure.CutClosed :
                aborted ? StoppedSaveCutFailure.CutAborted :
                StoppedSaveCutFailure.None;
            if (sealedCut) return false;
            if (aborted)
            {
                failure = StoppedSaveCutFailure.None;
                return true;
            }
            aborted = true;
            SaveCutWriterGate.Release(this);
            failure = StoppedSaveCutFailure.None;
            return true;
        }

        /// <summary>
        /// Admits the coordinated writer for this exact cut on the current call
        /// stack. Ordinary writers are refused while the cut is open. The scope
        /// must be disposed before the cut seals or aborts.
        /// </summary>
        internal bool TryEnterWriter(out WriterScope scope)
        {
            scope = null;
            if (sealedCut || aborted) return false;
            if (!EnsureCurrent(out _)) return false;
            if (!SaveCutWriterGate.TryEnterOwnerWriter(this)) return false;
            var candidate = new WriterScope(this);
            if (!EnsureCurrent(out _))
            {
                candidate.Dispose();
                return false;
            }
            scope = candidate;
            return true;
        }

        internal sealed class WriterScope : IDisposable
        {
            private readonly StoppedSaveCut owner;
            private bool released;

            // The owner-writer depth is thread-static, so a scope must be
            // disposed on the same thread that entered it.
            internal WriterScope(StoppedSaveCut ownedOwner)
            {
                owner = ownedOwner;
            }

            public void Dispose()
            {
                if (released) return;
                released = true;
                SaveCutWriterGate.ExitOwnerWriter(owner);
            }
        }

        /// <summary>
        /// True while the cut may still collect records. A sealed or aborted cut
        /// is inert even if the session is still alive.
        /// </summary>
        public bool IsCurrent()
        {
            return EnsureCurrent(out _);
        }

        /// <summary>
        /// Reads a recorded member without changing the cut. A member that has not
        /// produced a record yet is absent; a sealed cut still exposes the records
        /// it froze, while an aborted cut exposes none.
        /// </summary>
        public bool TryGetRecord(ulong steamId,
            out CheckpointCharacterReference record)
        {
            record = null;
            if (steamId == 0UL || aborted) return false;
            return records.TryGetValue(steamId, out record) && record != null;
        }

        private bool EnsureCurrent(out StoppedSaveCutFailure failure)
        {
            failure = CurrentFailure();
            if (!IsOpen || checkingCurrent) return false;

            failure = StoppedSaveCutFailure.SessionChanged;
            checkingCurrent = true;
            try
            {
                ulong host = currentHostSteamId();
                if (!IsOpen)
                {
                    failure = ClosedFailure();
                    return false;
                }
                if (host != hostSteamId) return false;

                CampaignRevisionReference head = currentHead();
                if (!IsOpen)
                {
                    failure = ClosedFailure();
                    return false;
                }
                if (head == null || !head.Equals(parentHead))
                {
                    failure = StoppedSaveCutFailure.HeadMismatch;
                    return false;
                }

                bool current = isCurrent();
                if (!IsOpen)
                {
                    failure = ClosedFailure();
                    return false;
                }
                if (!current) return false;
            }
            catch (Exception)
            {
                failure = IsOpen ? StoppedSaveCutFailure.SessionChanged :
                    ClosedFailure();
                return false;
            }
            finally { checkingCurrent = false; }

            if (!IsOpen)
            {
                failure = ClosedFailure();
                return false;
            }
            failure = StoppedSaveCutFailure.None;
            return true;
        }

        private bool IsOpen => !sealedCut && !aborted;

        private StoppedSaveCutFailure ClosedFailure()
            => sealedCut ? StoppedSaveCutFailure.CutClosed :
                aborted ? StoppedSaveCutFailure.CutAborted :
                StoppedSaveCutFailure.CutClosed;

        private StoppedSaveCutFailure CurrentFailure()
            => sealedCut ? StoppedSaveCutFailure.CutClosed :
                aborted ? StoppedSaveCutFailure.CutAborted :
                StoppedSaveCutFailure.SessionChanged;
    }
}
