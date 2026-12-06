using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The plain facts of one shadow observation: the exact committed head a
    /// joining set was judged against, the authenticated joining actors, and the
    /// callbacks the evaluator may use. Everything is captured before the
    /// evaluator runs; it never reads a live manager.
    /// <para>
    /// <paramref name="joiningActors"/> must already be authenticated by the
    /// caller (the lobby roster at host start, the accepted request's peer at a
    /// running join). <paramref name="claimOf"/> is the only source of a
    /// recorded lineage; with none, every returning actor reads as
    /// <see cref="ReturningShadowKind.NoClaim"/> and no storage is touched.
    /// </para>
    /// </summary>
    internal sealed class ReturningShadowObservation
    {
        internal const int MaximumActors = 4;

        private readonly ulong[] actors;

        internal ReturningShadowObservation(ReturningShadowTrigger trigger,
            CampaignRevisionReference head, ulong hostSteamId, ulong lobbyId,
            ulong sessionEpoch, string nativeSlot, IReadOnlyList<ulong> joiningActors,
            Func<ulong, bool> isNewcomer, Func<bool> stillCurrent, Action<string> sink,
            Func<ulong, CharacterRecordLineage> claimOf = null, string storeRoot = null,
            ICheckpointPublicationFiles files = null)
        {
            Trigger = trigger;
            Head = head ?? throw new ArgumentNullException(nameof(head));
            HostSteamId = hostSteamId;
            LobbyId = lobbyId;
            SessionEpoch = sessionEpoch;
            NativeSlot = nativeSlot;
            IsNewcomer = isNewcomer;
            StillCurrent = stillCurrent;
            Sink = sink;
            ClaimOf = claimOf;
            StoreRoot = storeRoot;
            Files = files;

            // At most one lobby of players, in the caller's order, without
            // zero or repeated identities.
            var kept = new List<ulong>(MaximumActors);
            for (int i = 0; joiningActors != null && i < joiningActors.Count &&
                kept.Count < MaximumActors; i++)
            {
                ulong actor = joiningActors[i];
                if (actor != 0UL && !kept.Contains(actor)) kept.Add(actor);
            }
            actors = kept.ToArray();
        }

        internal ReturningShadowTrigger Trigger { get; }
        internal CampaignRevisionReference Head { get; }
        internal ulong HostSteamId { get; }
        internal ulong LobbyId { get; }
        internal ulong SessionEpoch { get; }
        internal string NativeSlot { get; }
        internal Func<ulong, bool> IsNewcomer { get; }
        internal Func<bool> StillCurrent { get; }
        internal Action<string> Sink { get; }
        internal Func<ulong, CharacterRecordLineage> ClaimOf { get; }
        internal string StoreRoot { get; }
        internal ICheckpointPublicationFiles Files { get; }

        internal ulong[] CopyActors() => (ulong[])actors.Clone();
    }

    /// <summary>
    /// Evidence harvesting for the returning-character path, taken where the
    /// host already classifies its joining actors: it computes, for each actor,
    /// the carry-forward decision the retained records would give against the
    /// exact head the host judged, logs one line, and keeps a bounded summary
    /// in <see cref="ReturningShadowLog.Shared"/>.
    /// <para>
    /// It is a shadow. It never selects, prepares, admits, installs or writes
    /// anything, never changes a join outcome, and never throws into the join
    /// path: any failure becomes an <see cref="ReturningShadowKind.Unavailable"/>
    /// entry and the caller continues. Ordinary return stays refused.
    /// </para>
    /// <para>
    /// Storage is read once per observation and only when an actor has a
    /// recorded claim: the head file, then the head's own committed container
    /// through the read-only custody the retention review uses. It never calls
    /// the store's recovering readers, which rewrite their index and witness
    /// evidence and may finish an interrupted publication. The decision is the
    /// same cascade <c>CheckpointPublicationStore.DecideReturnAtCurrent</c>
    /// runs after it has opened the head (retained records, then a history
    /// membership proof or the head's own continue link), so a claim older than
    /// one link on a manifest without history is reported as unproven by this
    /// bounded reader rather than guessed. The cascade itself lives in
    /// <see cref="ReturningCharacterExactHeadDecision"/>, which the shadow feeds
    /// with the manifest it has just read and which the host's ordinary-return
    /// claim exchange shares.
    /// </para>
    /// </summary>
    internal static class ReturningCharacterShadow
    {
#if CHECKPOINT_DURABILITY_TEST_SEAM
        internal static Action<string> EvaluationProbeForTest;
        private static void ProbeForTest(ulong actor) =>
            EvaluationProbeForTest?.Invoke(actor.ToString());
#else
        private static void ProbeForTest(ulong actor) { }
#endif

        /// <summary>
        /// Evaluates every joining actor of one observation and records one line
        /// per actor. Returns how many entries were recorded. Never throws, and
        /// no callback runs while the shared log is locked.
        /// </summary>
        internal static int Observe(ReturningShadowObservation observation)
        {
            int recorded = 0;
            try
            {
                if (observation == null) return 0;
                ProbeForTest(0UL);
                ulong[] actors = observation.CopyActors();
                var head = new HeadView(observation);
                for (int i = 0; i < actors.Length; i++)
                {
                    ReturningShadowEntry entry;
                    try
                    {
                        ProbeForTest(actors[i]);
                        entry = Evaluate(observation, actors[i], head);
                    }
                    catch (Exception ex)
                    {
                        entry = Entry(observation, actors[i], ReturningShadowKind.Unavailable,
                            "evaluation_failed:" + ex.GetType().Name.ToLowerInvariant(), "none");
                    }

                    // Keep the evidence first; the sink is a caller callback.
                    try
                    {
                        ReturningShadowLog.Shared.Record(entry);
                        recorded++;
                    }
                    catch (Exception) { }
                    try { observation.Sink?.Invoke(entry.Line); }
                    catch (Exception) { }
                }
            }
            catch (Exception ex)
            {
                // A failure beyond one actor's evaluation ends the observation, is
                // logged, and leaves the caller's route untouched.
                try
                {
                    observation?.Sink?.Invoke(ReturningShadowEntry.LinePrefix +
                        "observation failed safely: " +
                        ReturningShadowEntry.Token(ex.GetType().Name.ToLowerInvariant()));
                }
                catch (Exception) { }
            }
            return recorded;
        }

        /// <summary>Decides one actor without logging or recording.</summary>
        internal static ReturningShadowEntry Evaluate(ReturningShadowObservation o, ulong actor)
            => Evaluate(o, actor, new HeadView(o));

        private static ReturningShadowEntry Evaluate(ReturningShadowObservation o, ulong actor,
            HeadView head)
        {
            if (!IsLive(o.StillCurrent))
                return Entry(o, actor, ReturningShadowKind.Unavailable,
                    "session_not_current", "none");

            bool newcomer = false;
            if (o.IsNewcomer != null)
            {
                try { newcomer = o.IsNewcomer(actor); }
                catch (Exception)
                {
                    return Entry(o, actor, ReturningShadowKind.Unavailable,
                        "membership_check_failed", "none");
                }
            }
            if (newcomer)
                return Entry(o, actor, ReturningShadowKind.NotEnrolled,
                    "never_enrolled", "none");

            CharacterRecordLineage claim = null;
            if (o.ClaimOf != null)
            {
                try { claim = o.ClaimOf(actor); }
                catch (Exception)
                {
                    return Entry(o, actor, ReturningShadowKind.Unavailable,
                        "claim_source_failed", "none");
                }
            }
            if (claim == null)
                return Entry(o, actor, ReturningShadowKind.NoClaim,
                    "no_recorded_claim", "none");

            string claimText = DescribeClaim(o, claim);
            if (!head.TryOpen(out string unavailable))
                return Entry(o, actor, ReturningShadowKind.Unavailable, unavailable, claimText);

            CharacterRecordDecision decision = head.Decide(actor, claim,
                out CampaignHeadFailure ancestryFailure, out string detail);

            // The decision answers for the head the store held when it was read.
            // Report it only while that is still the head the host judged.
            if (!head.IsStillHead())
                return Entry(o, actor, ReturningShadowKind.Unavailable,
                    "head_changed", claimText);
            if (!IsLive(o.StillCurrent))
                return Entry(o, actor, ReturningShadowKind.Unavailable,
                    "session_changed", claimText);

            Classify(decision, ancestryFailure, CheckpointPublicationFailure.None,
                out ReturningShadowKind kind, out string reason);
            if (decision == CharacterRecordDecision.UnprovenAncestry && detail != null)
                reason = "unproven_ancestry:" + detail;
            return Entry(o, actor, kind, reason, claimText);
        }

        /// <summary>
        /// The pure mapping from the carry-forward decision (and the failures it
        /// reports) to a shadow kind and a code-owned reason token.
        /// </summary>
        internal static void Classify(CharacterRecordDecision decision,
            CampaignHeadFailure ancestryFailure,
            CheckpointPublicationFailure publicationFailure,
            out ReturningShadowKind kind, out string reason)
        {
            switch (decision)
            {
                case CharacterRecordDecision.Current:
                    kind = ReturningShadowKind.Current;
                    reason = "record_matches_head";
                    return;
                case CharacterRecordDecision.CarryForward:
                    kind = ReturningShadowKind.CarryForward;
                    reason = "ancestor_proven_record_unchanged";
                    return;
                case CharacterRecordDecision.SupersededByHostRecord:
                    kind = ReturningShadowKind.Superseded;
                    reason = "host_record_advanced";
                    return;
                case CharacterRecordDecision.UnknownCharacter:
                    kind = ReturningShadowKind.NotEnrolled;
                    reason = "head_has_no_record";
                    return;
                case CharacterRecordDecision.ProfileNotLineageAware:
                    kind = ReturningShadowKind.NoClaim;
                    reason = "no_recorded_claim";
                    return;
                case CharacterRecordDecision.DivergentCampaign:
                    kind = ReturningShadowKind.Refused;
                    reason = "divergent_campaign";
                    return;
                case CharacterRecordDecision.Rewind:
                    kind = ReturningShadowKind.Refused;
                    reason = "recorded_head_ahead";
                    return;
                case CharacterRecordDecision.SameRevisionConflict:
                    kind = ReturningShadowKind.Refused;
                    reason = "same_revision_conflict";
                    return;
                case CharacterRecordDecision.UnprovenAncestry:
                    // The store reports a real ancestry verdict with no failure
                    // or a historical-proof failure; anything else (a busy
                    // lease, a missing head, a storage error) means no verdict.
                    if (publicationFailure == CheckpointPublicationFailure.None ||
                        publicationFailure == CheckpointPublicationFailure.HistoricalAncestryUnproven ||
                        publicationFailure == CheckpointPublicationFailure.HistoricalAncestryLimitExceeded)
                    {
                        kind = ReturningShadowKind.Refused;
                        reason = ancestryFailure == CampaignHeadFailure.ChainTooLong ||
                            publicationFailure == CheckpointPublicationFailure.HistoricalAncestryLimitExceeded
                            ? "unproven_ancestry:chain_too_long"
                            : "unproven_ancestry";
                        return;
                    }
                    kind = ReturningShadowKind.Unavailable;
                    reason = "store_" + Snake(publicationFailure.ToString());
                    return;
                default:
                    kind = ReturningShadowKind.Unavailable;
                    reason = "unknown_decision";
                    return;
            }
        }

        /// <summary>
        /// One read-only view of the head the host judged, opened at most once
        /// per observation and only when an actor needs it.
        /// </summary>
        private sealed class HeadView
        {
            private readonly ReturningShadowObservation observation;
            private bool attempted;
            private string unavailable;
            private string rootPath;
            private ICheckpointPublicationFiles files;
            private ReturningCharacterExactHeadDecision.ServedHead served;

            internal HeadView(ReturningShadowObservation observation)
            {
                this.observation = observation;
            }

            internal bool TryOpen(out string reason)
            {
                if (!attempted)
                {
                    attempted = true;
                    unavailable = Open();
                }
                reason = unavailable;
                return unavailable == null;
            }

            private string Open()
            {
                CampaignRevisionReference judged = observation.Head;
                if (string.IsNullOrEmpty(observation.StoreRoot)) return "store_unavailable";
                if (!CheckpointPublicationStore.TryResolveRoot(observation.StoreRoot,
                        out rootPath, out _))
                    return "store_invalid_root";
                files = observation.Files ??
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
                if (!IsStoreHeadAt(observation.StoreRoot, judged)) return "head_changed";

                CheckpointStagedCandidate candidate;
                if (!CheckpointPublicationStore.TryOpenVerifiedCommittedContainer(rootPath,
                        judged, files, out candidate))
                    return "head_container_unavailable";
                CheckpointManifest manifest;
                try
                {
                    manifest = candidate.Manifest;
                }
                finally
                {
                    try { candidate.Dispose(); }
                    catch (Exception) { }
                }

                // The shared exact-head decision adopts the manifest (its retained
                // records and head reference) and refuses one that is not exactly
                // the head the host judged.
                if (!ReturningCharacterExactHeadDecision.ServedHead.TryCreate(manifest, judged,
                        rootPath, out served, out _))
                    return "head_container_unusable";
                return null;
            }

            internal bool IsStillHead() => IsStoreHeadAt(observation.StoreRoot, observation.Head);

            private static bool IsStoreHeadAt(string root, CampaignRevisionReference expected)
            {
                try
                {
                    return CheckpointPublicationStore.TryReadHead(root, expected.CampaignId,
                            out CampaignRevisionReference current, out _) &&
                        current != null && current.Equals(expected);
                }
                catch (Exception) { return false; }
            }

            /// <summary>
            /// The cascade <c>DecideReturnAtCurrent</c> runs once the head is
            /// open, decided by the shared read-only exact-head decision.
            /// </summary>
            internal CharacterRecordDecision Decide(ulong actor, CharacterRecordLineage claim,
                out CampaignHeadFailure ancestryFailure, out string detail)
                => served.Decide(actor, claim, out ancestryFailure, out detail);
        }

        private static bool IsLive(Func<bool> stillCurrent)
        {
            if (stillCurrent == null) return true;
            try { return stillCurrent(); }
            catch (Exception) { return false; }
        }

        private static string DescribeClaim(ReturningShadowObservation o,
            CharacterRecordLineage claim)
        {
            string text = "r" + claim.Head.Revision + ":" +
                claim.Head.DigestText.Substring(0, 8) + "/c" + claim.CharacterRevision;
            if (claim.Head.CampaignId != o.Head.CampaignId)
                text += "@" + claim.Head.CampaignIdText.Substring(0, 8);
            return text;
        }

        private static ReturningShadowEntry Entry(ReturningShadowObservation o, ulong actor,
            ReturningShadowKind kind, string reason, string claim)
        {
            return new ReturningShadowEntry(o.Trigger, actor, actor == o.HostSteamId,
                o.Head.CampaignId, o.Head.Revision, o.Head.GetManifestHash(), kind, reason,
                claim, o.LobbyId, o.SessionEpoch, o.NativeSlot);
        }

        private static string Snake(string name)
        {
            var text = new System.Text.StringBuilder(name.Length + 4);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c >= 'A' && c <= 'Z')
                {
                    if (i > 0) text.Append('_');
                    text.Append((char)(c + ('a' - 'A')));
                }
                else text.Append(c);
            }
            return text.ToString();
        }
    }
}
