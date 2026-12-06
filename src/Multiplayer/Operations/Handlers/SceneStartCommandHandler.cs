using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's decision for scene.start:v1 (decisions 89-92). The host checks the sender, the session, the
    /// scene and the trigger kind, the spot (decision 87), the preconditions, the one-shot, one copy at a time,
    /// and the coverage table, through <see cref="SceneStartPolicy"/>. An accepted named start is recorded in the
    /// session-only book and fanned out to every member as an approval notice. An accepted open start (d-cov3c) is
    /// recorded as the runner's running copy only, with no notice, so the runner's write token is live and no
    /// observer gets one. Nothing is saved, and no campaign head moves, because the runner's game does the scene's
    /// own writes through existing lanes.
    /// </summary>
    internal sealed class SceneStartCommandHandler : IHostCommandHandler
    {
        private readonly Func<SceneStartBook> currentBook;
        private readonly Func<ActorOperationHeadLedger> currentHeads;
        private readonly Func<SceneStartHostSeams> currentSeams;

        public SceneStartCommandHandler(
            Func<SceneStartBook> currentBook,
            Func<ActorOperationHeadLedger> currentHeads,
            Func<SceneStartHostSeams> currentSeams)
        {
            this.currentBook = currentBook ?? throw new ArgumentNullException(nameof(currentBook));
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
            this.currentSeams = currentSeams ?? throw new ArgumentNullException(nameof(currentSeams));
        }

        public string HandlerToken => SceneStartWire.Token;

        public int MaximumPayloadBytes => SceneStartWire.MaximumPayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return DeriveTriggerIdentity(canonicalPayload, out expected);
        }

        /// <summary>The trigger identity of one scene.start:v1 request, from its canonical payload.</summary>
        internal static bool DeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            return SceneStartWire.TryDeriveRequestDigest(canonicalPayload, out byte[] digest) &&
                ActorOperationTriggerIdentity.TryCreate(SceneStartWire.Token, digest, out expected, out ActorOperationFailure _);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null ||
                !SceneStartWire.TryDecodePayload(canonicalPayload, out byte kind, out long callingObject,
                    out float guestX, out float guestY, out float guestZ, out string guestZone,
                    out ulong generation, out ulong sequence, out byte[] nonce, out string sceneId,
                    out long eventUniqueId, out string eventObjId, out byte[] targetStartNonce))
            {
                return null;
            }

            // Fail closed: the actor must be admitted in this epoch, hold heads, and present the revisions the ledger holds.
            ActorOperationHeadLedger heads = currentHeads();
            if (heads == null ||
                heads.CurrentSessionEpoch != context.SessionEpoch ||
                !heads.IsAdmittedActor(context.AuthenticatedActorSteamId) ||
                !heads.TryGetHeads(context.AuthenticatedActorSteamId, out ulong campaignRevision,
                    out ulong characterRevision) ||
                campaignRevision != context.ExpectedCampaignRevision ||
                characterRevision != context.ExpectedCharacterRevision)
            {
                return null;
            }

            SceneStartBook book = currentBook();
            SceneStartHostSeams seams = currentSeams();
            if (book == null || seams == null || seams.Facts == null || seams.Coverage == null)
                return null;

            ulong runner = context.AuthenticatedActorSteamId;
            if (!book.IsFresh(runner, generation, sequence, nonce, out bool sequenceAdvances, out bool nonceFresh))
            {
                // A stale or repeated request is answered as stale and changes nothing.
                return Reject(context, SceneStartWire.StaleCode);
            }

            book.NoteRequest(runner, sequence, nonce);
            // The backstop of the open copy records (slice g-life1, note GH): a record whose end never came expires first, so every
            // request below is judged on the live book. A host with no clock keeps its open records until their end or the departure.
            float? clock = seams.ObjectGraphs?.ClockSeconds();
            if (clock.HasValue)
                book.ExpireOpenStarts(clock.Value);
            if (kind == SceneStartWire.ObjectGraphKind)
                return ExecuteObjectGraph(context, book, seams, runner, generation, callingObject, guestX, guestY, guestZone,
                    sceneId, eventUniqueId, nonce, campaignRevision, characterRevision);
            if (kind == SceneStartWire.ObjectGraphEndKind)
                return ExecuteObjectGraphEnd(context, book, seams, runner, callingObject, sceneId, eventUniqueId,
                    targetStartNonce, campaignRevision, characterRevision);

            var facts = new SceneStartFacts
            {
                SenderAdmitted = true,
                SessionCurrent = generation == book.Generation,
                NonceFresh = nonceFresh,
                SequenceAdvances = sequenceAdvances,
            };
            // The fresh-request path above already refused every stale value, so these flags hold here.

            if (!seams.Facts.TryReadScene(sceneId, out bool lobbyHost, out byte startKind))
                return Reject(context, SceneStartWire.NotInScopeCode);
            facts.LobbyHostScene = lobbyHost;
            facts.SceneStartKind = startKind;
            // An object event start runs only for the member the host granted that object's death (decision 106, note ET).
            if (!seams.Facts.ObjectEventAdmitted(sceneId, runner, eventUniqueId, eventObjId))
                return Reject(context, SceneStartWire.WrongTriggerCode);

            // Anti-spoof: the reported position must match the host's live view of the sender's character.
            facts.GuestAtLivePosition = seams.Facts.TryReadLivePosition(runner, out float liveX, out float liveY,
                    out float _, out string liveZone) &&
                SceneStartPolicy.IsWithinLiveTolerance(guestX, guestY, guestZone, liveX, liveY, liveZone);
            facts.PreconditionsMet = seams.Facts.PreconditionsMet(sceneId, runner);
            facts.AlreadyDone = seams.Facts.AlreadyDone(sceneId);
            // An open start is refused only for another runner's copy (d-cov3c): the runner's own older copy is replaced.
            // The one copy of a scene is keyed by its copy key, so a mixed scene's named and open starts share one record (note GC).
            string copyKey = seams.Facts.CopyKey(sceneId);
            facts.AlreadyUnderWay = (kind == SceneStartWire.OpenKind
                    ? book.IsUnderWayByOther(runner, copyKey)
                    : book.IsUnderWay(copyKey)) || seams.Facts.HostRunsScene(sceneId);
            facts.Covered = seams.Coverage.IsCovered(sceneId);
            facts.CraftEndProven = kind != SceneStartWire.CraftEndKind ||
                seams.Facts.CraftEndHolds(sceneId, runner, callingObject);
            facts.HostActivityUnseen = seams.Facts.HostActivityUnseen();

            byte? code = SceneStartPolicy.Decide(facts, kind);
            if (code == null)
                return null;
            if (code.Value != SceneStartWire.AcceptedCode)
                return Reject(context, code.Value);

            if (kind == SceneStartWire.OpenKind)
            {
                // An open start mints the runner's own write token (d-cov3c). It stages no notice for the members.
                if (!book.TryBeginOpen(runner, copyKey, nonce, clock))
                    return Reject(context, SceneStartWire.UnderWayCode);
                return Committed(campaignRevision, characterRevision, SceneStartWire.AcceptedCode);
            }

            // Commit the approval in the book first. The notice is sent later, by SceneStartDispatch, and only
            // once this answer is committed as an accepted start.
            if (!book.TryApprove(runner, copyKey, nonce, out ulong _))
                return Reject(context, SceneStartWire.UnderWayCode);
            return Committed(campaignRevision, characterRevision, SceneStartWire.AcceptedCode);
        }

        /// <summary>
        /// An object-graph start (decision 116, note GG, slice s-body3a). The reviewed scene and its one object are checked, the
        /// spot is checked against the host's view (decision 87), and the object's token is minted once per run. The token is the
        /// runner's write lane for that object: its writes are applied through the scene write path under the minted nonce. No
        /// approval notice is staged, so no member is told. A refusal changes nothing.
        /// </summary>
        private static ActorOperationTerminalResult ExecuteObjectGraph(ActorOperationContext context, SceneStartBook book,
            SceneStartHostSeams seams, ulong runner, ulong generation, long callingObject, float guestX, float guestY,
            string guestZone, string sceneId, long eventUniqueId, byte[] nonce, ulong campaignRevision, ulong characterRevision)
        {
            ISceneObjectGraphHostFacts objects = seams.ObjectGraphs;
            if (objects == null || seams.Facts == null)
                return null;
            // A graph start names no catalog event object (layout 4): one that carries one is refused as the wrong trigger.
            if (eventUniqueId != 0L)
                return Reject(context, SceneStartWire.WrongTriggerCode);
            // A token whose guest's end never came expires first, so a start after the backstop is judged on the live book.
            book.ExpireObjectGraphs(objects.ClockSeconds());

            string key = SceneObjectGraphs.KeyOf(sceneId, callingObject);
            bool found = objects.TryReadObject(callingObject, out string objId, out float objectX, out float objectY,
                out string objectZone);
            bool live = seams.Facts.TryReadLivePosition(runner, out float liveX, out float liveY, out float _,
                out string liveZone);
            var facts = new SceneObjectGraphStartFacts
            {
                SenderAdmitted = true,
                SessionCurrent = generation == book.Generation,
                SceneReviewed = SceneObjectGraphs.IsReviewedScene(sceneId),
                ObjectFound = found,
                ObjectIdReviewed = found && SceneObjectGraphs.IsReviewedObject(sceneId, objId),
                GuestAtLivePosition = live && SceneStartPolicy.IsWithinLiveTolerance(guestX, guestY, guestZone, liveX, liveY, liveZone),
                ObjectInReach = found && live && SceneWriteReach.IsWithinTargetReach(liveX, liveY, liveZone, objectX, objectY,
                    objectZone),
                TokenFree = !book.IsUnderWay(key),
            };

            byte? code = SceneObjectGraphStartPolicy.Decide(facts);
            if (code == null)
                return null;
            if (code.Value != SceneStartWire.AcceptedCode)
                return Reject(context, code.Value);

            // One token per object per run: the mint refuses a key that is live or staged (the seeded break of this rule).
            float now = objects.ClockSeconds();
            if (!book.TryMintObjectGraph(runner, key, nonce, now))
                return Reject(context, SceneStartWire.UnderWayCode);
            return Committed(campaignRevision, characterRevision, SceneStartWire.AcceptedCode);
        }

        /// <summary>
        /// The guest's end of a reviewed object graph's run (slice s-body3b, kind <see cref="SceneStartWire.ObjectGraphEndKind"/>).
        /// The object is named as the start named it, and the runner's own live token for it is released, so the write token
        /// ends with the run and the object can start again. A runner with no live token gets NotInScope and nothing changes.
        /// A scene that is not a reviewed object graph is the end of an open copy (slice g-life1, note GH), handled by
        /// <see cref="ExecuteOpenStartEnd"/>, except the sermon's pray scene (P2EH-S2): that end releases the sermon starter's pray
        /// copy through <see cref="SceneStartBook.ReleaseSermon"/>.
        /// </summary>
        private static ActorOperationTerminalResult ExecuteObjectGraphEnd(ActorOperationContext context, SceneStartBook book,
            SceneStartHostSeams seams, ulong runner, long callingObject, string sceneId, long eventUniqueId,
            byte[] targetStartNonce, ulong campaignRevision, ulong characterRevision)
        {
            if (!SceneObjectGraphs.IsReviewedScene(sceneId))
            {
                if (eventUniqueId != 0L || callingObject <= 0L)
                    return Reject(context, SceneStartWire.NotInScopeCode);
                // P2EH-S2: the sermon starter's end of the pray copy the sermon handler registered (not an open record). The
                // runner's own live pray copy under the press nonce ends once, with its write-ledger entries; any other runner,
                // nonce, replacement, give-back or departed copy gets NotInScope and nothing changes.
                if (string.Equals(sceneId, SceneStartBook.SermonScene, StringComparison.Ordinal))
                {
                    if (!book.ReleaseSermon(runner, SceneStartBook.SermonScene, targetStartNonce))
                        return Reject(context, SceneStartWire.NotInScopeCode);
                    return Committed(campaignRevision, characterRevision, SceneStartWire.AcceptedCode);
                }

                return ExecuteOpenStartEnd(context, book, seams, runner, sceneId, targetStartNonce,
                    campaignRevision, characterRevision);
            }

            if (seams.ObjectGraphs == null)
                return null;
            if (eventUniqueId != 0L || callingObject <= 0L)
                return Reject(context, SceneStartWire.NotInScopeCode);

            string key = SceneObjectGraphs.KeyOf(sceneId, callingObject);
            book.ExpireObjectGraphs(seams.ObjectGraphs.ClockSeconds());
            if (!book.ReleaseObjectGraph(runner, key, targetStartNonce))
                return Reject(context, SceneStartWire.NotInScopeCode);
            return Committed(campaignRevision, characterRevision, SceneStartWire.AcceptedCode);
        }

        /// <summary>
        /// The guest's end of an open copy (slice g-life1, note GH): the guest's copy of this open-route scene ended, so the runner's
        /// open copy record for the scene's copy key is released once. The copy key is the one the start used. A record that is not
        /// the runner's open record (another runner's, a named approval's, or none) gets NotInScope and nothing changes.
        /// </summary>
        private static ActorOperationTerminalResult ExecuteOpenStartEnd(ActorOperationContext context, SceneStartBook book,
            SceneStartHostSeams seams, ulong runner, string sceneId, byte[] targetStartNonce,
            ulong campaignRevision, ulong characterRevision)
        {
            if (!book.ReleaseOpenStart(runner, seams.Facts.CopyKey(sceneId), targetStartNonce))
                return Reject(context, SceneStartWire.NotInScopeCode);
            return Committed(campaignRevision, characterRevision, SceneStartWire.AcceptedCode);
        }

        private static ActorOperationTerminalResult Committed(ulong campaignRevision, ulong characterRevision, byte code)
        {
            return ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                campaignRevision,
                characterRevision,
                SceneStartWire.EncodeAnswer(code),
                out ActorOperationTerminalResult committed)
                ? committed
                : null;
        }

        private static ActorOperationTerminalResult Reject(ActorOperationContext context, byte code)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                SceneStartWire.EncodeAnswer(code),
                out ActorOperationTerminalResult refused)
                ? refused
                : null;
        }
    }
}
