using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's decision for scene.write:v1 (decisions 87, 90 and CS). The host checks the sender and the session, the
    /// runner's live token for the scene, the graph's reach, the node, the target, one write per token, node and firing,
    /// and the applier, through <see cref="SceneWritePolicy"/>. The write is reserved in the session-only ledger, then
    /// applied, then answered. Nothing is saved, and the write's own state change goes through the applier.
    /// </summary>
    internal sealed class SceneWriteCommandHandler : IHostCommandHandler
    {
        private readonly Func<SceneStartBook> currentBook;
        private readonly Func<SceneWriteLedger> currentLedger;
        private readonly Func<ActorOperationHeadLedger> currentHeads;
        private readonly Func<SceneWriteHostSeams> currentSeams;

        public SceneWriteCommandHandler(
            Func<SceneStartBook> currentBook,
            Func<SceneWriteLedger> currentLedger,
            Func<ActorOperationHeadLedger> currentHeads,
            Func<SceneWriteHostSeams> currentSeams)
        {
            this.currentBook = currentBook ?? throw new ArgumentNullException(nameof(currentBook));
            this.currentLedger = currentLedger ?? throw new ArgumentNullException(nameof(currentLedger));
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
            this.currentSeams = currentSeams ?? throw new ArgumentNullException(nameof(currentSeams));
        }

        public string HandlerToken => SceneWriteWire.Token;

        public int MaximumPayloadBytes => SceneWriteWire.MaximumPayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            return SceneWriteWire.TryDeriveRequestDigest(canonicalPayload, out byte[] digest) &&
                ActorOperationTriggerIdentity.TryCreate(SceneWriteWire.Token, digest, out expected, out ActorOperationFailure _);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null || !SceneWriteWire.TryDecodePayload(canonicalPayload, out SceneWriteRequest request))
                return null;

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
            SceneWriteLedger ledger = currentLedger();
            SceneWriteHostSeams seams = currentSeams();
            if (book == null || ledger == null || seams == null || seams.Facts == null || seams.NodeIndex == null)
                return null;

            ulong runner = context.AuthenticatedActorSteamId;
            // The reach is decided first. A graph outside the scene's reach is never read from the node index.
            bool graphInReach = seams.Facts.GraphInReach(request.Scene, request.Graph);
            var facts = new SceneWriteFacts
            {
                SenderAdmitted = true,
                SessionCurrent = book.Generation == context.SessionEpoch,
                TokenLive = book.IsLiveToken(runner, request.Scene, request.Token),
                GraphInReach = graphInReach,
                RequestKind = request.Kind,
                RequestLiterals = request.Literals,
                RequestTargetId = request.TargetId,
                WriteRecorded = ledger.Contains(request.Token, request.Scene, request.NodeIndex, request.Firing),
                TokenAtBound = ledger.CountFor(request.Token) >= SceneWriteLedger.MaximumWritesPerToken,
            };

            facts.NodeFound = SceneWritePolicy.ReadNode(graphInReach, seams.NodeIndex, request.Graph, request.NodeIndex,
                out string nodeKind, out SceneWriteLiteral[] nodeLiterals);
            facts.NodeKind = nodeKind;
            facts.NodeLiterals = nodeLiterals;
            facts.ApplierRegistered = facts.NodeFound && seams.Appliers.Has(nodeKind);
            facts.ComputedNames = facts.NodeFound ? seams.Appliers.ComputedNamesOf(nodeKind) : null;
            // An object-graph token (decision 116, note GG) names its one object, and writes only the reviewed nodes of its graph.
            if (SceneObjectGraphs.IsObjectKey(request.Scene) &&
                SceneObjectGraphs.TryParseKey(request.Scene, out string _, out long keyedObjectId))
            {
                facts.ObjectGraphNodeRefused = !facts.NodeFound || !SceneObjectGraphs.NodeReviewed(request.Graph, request.NodeIndex, nodeKind);
                facts.ObjectGraphTargetRefused = request.TargetIds == null || request.TargetIds.Length != 1 ||
                    request.TargetIds[0] != keyedObjectId;
            }

            var targets = new List<SceneWriteTarget>();
            if (request.TargetIds != null && request.TargetIds.Length > 0)
            {
                // Every named object is checked: it exists on the host, is not a player character's, is in the runner's zone and reach,
                // and is named once. The aggregate flags hold for the whole list, so the policy refuses a list with one bad object whole.
                facts.TargetCount = request.TargetIds.Length;
                facts.MultiTargetKind = seams.Appliers.TakesTargets(nodeKind);
                facts.TargetFound = true;
                facts.TargetInReach = true;
                bool runnerKnown = seams.Facts.TryReadRunnerPosition(runner, out float runnerX, out float runnerY, out string runnerZone);
                var named = new HashSet<long>();
                foreach (long id in request.TargetIds)
                {
                    if (!named.Add(id))
                        facts.DuplicateTargets = true;
                    bool found = seams.Facts.TryReadTarget(id, out float targetX, out float targetY, out string targetZone, out bool personal);
                    facts.TargetFound &= found;
                    facts.TargetPersonal |= found && personal;
                    facts.TargetInReach &= found && runnerKnown &&
                        SceneWriteReach.IsWithinTargetReach(runnerX, runnerY, runnerZone, targetX, targetY, targetZone);
                    if (found && !personal)
                        targets.Add(new SceneWriteTarget(id, targetX, targetY, targetZone));
                }
            }
            else
            {
                // A GD point is named by its tag in the request's literals. It resolves to one point on the host, and its reach is the
                // runner's distance to it (a GD point has no zone of its own).
                string gdPointTag = SceneWriteGDPointRequest.TagOf(nodeKind, request.Literals);
                if (gdPointTag != null)
                {
                    facts.GDPointTag = gdPointTag;
                    facts.GDPointFound = seams.Facts.TryReadGDPoint(gdPointTag, out float pointX, out float pointY);
                    facts.GDPointInReach = facts.GDPointFound &&
                        seams.Facts.TryReadRunnerPosition(runner, out float runnerX, out float runnerY, out string _) &&
                        SceneWriteReach.IsWithinPointReach(runnerX, runnerY, pointX, pointY);
                    if (facts.GDPointFound)
                        targets.Add(new SceneWriteTarget(gdPointTag, pointX, pointY));
                }
            }

            // A teleport names its destination point by tag as well as its target object (note DC). The destination resolves to one
            // point on the host and is within the runner's reach, the same check as a GD point target. The target stays the object.
            string teleportTag = SceneWriteTeleportRequest.TagOf(nodeKind, request.Literals);
            if (teleportTag != null)
            {
                facts.GDPointTag = teleportTag;
                facts.GDPointFound = seams.Facts.TryReadGDPoint(teleportTag, out float destinationX, out float destinationY);
                facts.GDPointInReach = facts.GDPointFound &&
                    seams.Facts.TryReadRunnerPosition(runner, out float runnerDestX, out float runnerDestY, out string _) &&
                    SceneWriteReach.IsWithinPointReach(runnerDestX, runnerDestY, destinationX, destinationY);
            }

            // A spawn names its point by coordinates (note DE). The point is within reach when the runner is within the cap of it.
            if (SceneWriteSpawnPoint.TryRead(nodeKind, request.Literals, nodeLiterals, out float spawnX, out float spawnY))
            {
                facts.SpawnPointNamed = true;
                facts.SpawnPointInReach = seams.Facts.TryReadRunnerPosition(runner, out float runnerX, out float runnerY, out string _) &&
                    SceneWriteReach.IsWithinPointReach(runnerX, runnerY, spawnX, spawnY);
            }

            // A stock or scheduled NPC's placement names its destination point by tag (note d-cov5g1). The point must resolve to one point on
            // the host. Its reach is checked unless the kind waives it (SceneWriteStockRequest). The target stays the NPC.
            string placementTag = SceneWriteStockRequest.DestinationTagOf(nodeKind, request.Literals);
            if (placementTag != null)
            {
                facts.GDPointTag = placementTag;
                facts.GDPointFound = seams.Facts.TryReadGDPoint(placementTag, out float stockX, out float stockY);
                facts.GDPointInReach = facts.GDPointFound && (SceneWriteStockRequest.WaivesDestinationReach(nodeKind) ||
                    (seams.Facts.TryReadRunnerPosition(runner, out float runnerStockX, out float runnerStockY, out string _) &&
                     SceneWriteReach.IsWithinPointReach(runnerStockX, runnerStockY, stockX, stockY)));
            }

            if (facts.TargetFound && SceneWriteStockRequest.WaivesTargetReach(nodeKind))
                facts.TargetInReach = true;

            byte? code = SceneWritePolicy.Decide(facts);
            if (code == null)
                return null;
            if (code.Value != SceneWriteWire.AppliedCode)
            {
                // A resend of an applied spawn is answered with the canonical ID the first answer named (note DE).
                if (code.Value == SceneWriteWire.DuplicateWriteCode &&
                    ledger.TryGetSpawnedId(request.Token, request.Scene, request.NodeIndex, request.Firing, out long knownId))
                    return RejectDuplicateSpawn(context, knownId);
                return Reject(context, code.Value);
            }

            // Reserve, then apply (decision CS). The write is recorded before its applier runs, so an applied write is always
            // recorded: a failure after the applier, or a resend, is answered DuplicateWrite and never applies it again. A
            // refusal that changed nothing releases the reservation. An applier that threw keeps it (its change may be partial).
            if (!ledger.TryRecord(runner, request.Scene, request.Token, request.NodeIndex, request.Firing))
                return Reject(context, SceneWriteWire.DuplicateWriteCode);
            // The sender is stamped for the applier (a spawn's origin). It is never on the wire.
            request.SenderSteamId = runner;
            byte applied = seams.Appliers.ApplyTargets(nodeKind, request, nodeLiterals, targets.ToArray(), out bool mayHaveChanged, out long spawnedId);
            if (applied != SceneWriteWire.AppliedCode)
            {
                if (!mayHaveChanged)
                    ledger.Release(runner, request.Scene, request.Token, request.NodeIndex, request.Firing);
                return Reject(context, applied);
            }

            if (spawnedId > 0L)
                ledger.NoteSpawnedId(request.Token, request.Scene, request.NodeIndex, request.Firing, spawnedId);
            return Committed(campaignRevision, characterRevision, SceneWriteWire.AppliedCode, spawnedId);
        }

        private static ActorOperationTerminalResult Committed(ulong campaignRevision, ulong characterRevision, byte code, long spawnedId)
        {
            // An applied spawn answers the canonical ID its object took (note DE); every other answer is the code alone.
            byte[] answer = spawnedId > 0L ? SceneWriteWire.EncodeSpawnAnswer(spawnedId) : SceneWriteWire.EncodeAnswer(code);
            return ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                campaignRevision,
                characterRevision,
                answer,
                out ActorOperationTerminalResult committed)
                ? committed
                : null;
        }

        private static ActorOperationTerminalResult RejectDuplicateSpawn(ActorOperationContext context, long spawnedId)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                SceneWriteWire.EncodeSpawnAnswer(SceneWriteWire.DuplicateWriteCode, spawnedId),
                out ActorOperationTerminalResult refused)
                ? refused
                : null;
        }

        private static ActorOperationTerminalResult Reject(ActorOperationContext context, byte code)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                SceneWriteWire.EncodeAnswer(code),
                out ActorOperationTerminalResult refused)
                ? refused
                : null;
        }
    }
}
