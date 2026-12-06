using System;
using System.Collections.Generic;
using Steamworks;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member side of the quest lifecycle routes. A member's game does not
    /// run a quest start or end that it asked for: the request goes to the host
    /// on quest.start:v1 or quest.end:v1, and the host's announcement (subtypes 4
    /// and 5) is what applies the committed change here, once. A refusal applies
    /// nothing; it is only logged. The encoding, the send and the one automatic
    /// resend of a stale request live in QuestLifecycleMemberRequests.
    /// </summary>
    public partial class QuestSync
    {
        /// <summary>
        /// The most quest revisions one member keeps. The bound stops a long session from growing the table
        /// without limit; a quest past it is sent at the declared revision and learns its revision from the answer.
        /// </summary>
        internal const int MaximumKnownQuestRevisions = 4096;

        /// <summary>The revision a quest is declared at, which a member assumes until the host answers it.</summary>
        internal const ulong DeclaredQuestRevision = 1UL;

        /// <summary>
        /// The most task revisions one member keeps, as for quests. A task past the bound is sent at zero, and it learns
        /// its revision from the answer.
        /// </summary>
        internal const int MaximumKnownTaskRevisions = 4096;

        // The member's latest knowledge of each quest's revision on the host, learned from the host's answers.
        // Cleared with the session.
        private readonly Dictionary<string, ulong> knownQuestRevisions = new Dictionary<string, ulong>(StringComparer.Ordinal);

        // The same for each task, keyed by the NPC and the task id. A task the host holds no row for is zero.
        private readonly Dictionary<string, ulong> knownTaskRevisions = new Dictionary<string, ulong>(StringComparer.Ordinal);

        // The member's own requests for a quest start or end that wait for the host, and the one native call each
        // committed request allows. Cleared with the session.
        private readonly QuestMemberNativeGate memberNativeGate = new QuestMemberNativeGate();

        private sealed class MemberStartRetryCandidate
        {
            internal MainGame Game;
            internal WorldGameObject Player;
            internal GameSave Save;
            internal QuestSystem Quests;
            internal QuestDefinition Definition;
            internal SteamP2PManager Transport;
            internal ActorOperationSessionBinding Session;
            internal HostCommandClientSender Sender;
            internal QuestMemberNativeGate.Ticket Ticket;
            internal bool Invalidated;
            internal bool Completed;
        }

        // The native start queue has already dequeued a held definition before
        // the Harmony prefix runs. This bounded table keeps that one intent
        // independently of any one request/ticket so the production update can
        // retry it after missing heads, a refusal or a timeout.
        private readonly Dictionary<string, MemberStartRetryCandidate> memberStartCandidates =
            new Dictionary<string, MemberStartRetryCandidate>(StringComparer.Ordinal);

        // Which held native calls were already warned about, so a trigger that fires at every quest check warns once
        // for each quest and direction. Bounded like the gate's tables; cleared with the session.
        private readonly HashSet<string> heldCallWarned = new HashSet<string>(StringComparer.Ordinal);

        partial void ResetQuestLifecycleRoute()
        {
            knownQuestRevisions.Clear();
            knownTaskRevisions.Clear();
            heldCallWarned.Clear();
            foreach (MemberStartRetryCandidate candidate in memberStartCandidates.Values)
                if (candidate != null) candidate.Invalidated = true;
            memberStartCandidates.Clear();
            memberNativeGate.Reset();
        }

        /// <summary>
        /// True the first time a held native call of this quest and direction is reported in the session. At the bound a
        /// quest the table has no room for is reported each time rather than growing the table.
        /// </summary>
        private bool FirstHeldCallWarning(bool start, string questId)
        {
            string key = (start ? "S" : "E") + questId;
            if (heldCallWarned.Contains(key)) return false;
            if (heldCallWarned.Count < 2 * QuestMemberNativeGate.MaximumTrackedQuests) heldCallWarned.Add(key);
            return true;
        }

        /// <summary>The save the member's requests are bound to. Null outside a game, which binds nothing.</summary>
        private static object CurrentSaveToken()
        {
            return MainGame.me?.save;
        }

        /// <summary>
        /// True for the one native quest start or end that the member's committed request allows, while its scope is open.
        /// The prefixes call this before they stop a member's native call. A host, or a game that is not online, is
        /// never allowed here.
        /// </summary>
        internal bool MemberNativeCallAllowed(bool start, string questId, bool succeeded)
        {
            return !IsHost && IsOnline && memberNativeGate.AllowNativeCall(questId, start, succeeded);
        }

        /// <summary>The StartQuest prefix allows only the exact committed definition captured for this member's request.</summary>
        internal bool MemberNativeStartCallAllowed(QuestSystem quests, QuestDefinition definition)
        {
            return !IsHost && IsOnline && quests != null && definition != null &&
                memberNativeGate.AllowNativeStartCall(definition.id, quests, definition, CurrentSaveToken());
        }

        /// <summary>Guest prefix after native has removed a ready definition and raised its start flag.</summary>
        internal bool MemberStartQuestPrefix(QuestSystem quests, QuestDefinition definition)
        {
            if (IsHost || !IsOnline) return true;
            if (quests == null || definition == null) return false;
            if (MemberNativeStartCallAllowed(quests, definition)) return true;

            var target = new QuestEventTarget();
            if (!target.IsNativeShapeCurrent() || !ReferenceEquals(target.Quests, quests) ||
                !target.ContainsDefinitionInCatalog(definition.id, definition))
            {
                if (FirstHeldCallWarning(true, definition.id))
                    CoopMod.Logger.LogWarning($"{LogPrefix} A native quest start was held because its current save or definition could not be verified: quest={definition.id}");
                // The call is stopped, but its queue step must not stay open: release it when this is the current save's
                // quest system, so the start flag does not hold every later quest start and end.
                ClearStoppedMemberStart(quests, verified: false);
                return false;
            }

            MemberStartRetryCandidate candidate = KeepMemberStartRetryCandidate(quests, definition);
            if (candidate == null)
            {
                if (FirstHeldCallWarning(true, definition.id))
                    CoopMod.Logger.LogWarning($"{LogPrefix} A native quest start was held and cannot be retried: there is no world-entry session for this player, or its role or actor does not match, or the retry table is full: quest={definition.id}");
                ClearStoppedMemberStart(quests);
                return false;
            }

            object save = CurrentSaveToken();
            if (memberNativeGate.TryGetCommittedNativeStart(definition.id, quests, definition, queued: false,
                    save, out QuestMemberNativeGate.Ticket committed))
            {
                bool ran = TryRunNativeQuestLifecycle(committed, out bool nativeCalled);
                if (ran) CompleteMemberStartRetryCandidate(candidate);
                if (!ran && nativeCalled)
                    CoopMod.Logger.LogWarning($"{LogPrefix} The host committed a quest start, but the local game did not finish it: quest={definition.id}");
                if (!ran && !nativeCalled)
                    ClearStoppedMemberStart(quests);
                return false;
            }
            if (memberNativeGate.IsWaitingFor(definition.id, true, save) ||
                memberNativeGate.IsInResendWait(definition.id, true, SteamP2PManager.HostCommandNowTicks(), save))
            {
                ClearStoppedMemberStart(quests);
                return false;
            }
            RequestNativeQuestStart(quests, definition, queued: false, candidate);
            ClearStoppedMemberStart(quests);
            return false;
        }

        private MemberStartRetryCandidate KeepMemberStartRetryCandidate(
            QuestSystem quests, QuestDefinition definition)
        {
            if (quests == null || definition == null || string.IsNullOrEmpty(definition.id)) return null;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            WorldGameObject player = game?.player;
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            if (game == null || save == null || player == null || !ReferenceEquals(save.quests, quests) ||
                transport == null || session == null || session.Role != ActorOperationSessionRole.Client ||
                session.LocalActorSteamId == 0UL || SteamUser.GetSteamID().m_SteamID != session.LocalActorSteamId)
                return null;
            if (!ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, save) ||
                !ReferenceEquals(game.player, player) || !ReferenceEquals(save.quests, quests) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session))
                return null;

            if (memberStartCandidates.TryGetValue(definition.id,
                    out MemberStartRetryCandidate prior) &&
                ReferenceEquals(prior.Game, game) && ReferenceEquals(prior.Player, player) &&
                ReferenceEquals(prior.Save, save) && ReferenceEquals(prior.Quests, quests) &&
                ReferenceEquals(prior.Definition, definition) && ReferenceEquals(prior.Transport, transport) &&
                ReferenceEquals(prior.Session, session))
                return prior;

            // A same-id definition replacement invalidates the old identity.
            // A later native trigger may establish a fresh candidate, but an
            // old response can never authorize the replacement definition.
            if (memberStartCandidates.TryGetValue(definition.id,
                    out MemberStartRetryCandidate replaced))
                InvalidateMemberStartRetryCandidate(replaced);
            if (memberStartCandidates.Count >= QuestMemberNativeGate.MaximumTrackedQuests)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} A quest start retry was not retained because its bounded candidate table is full: quest={definition.id}");
                return null;
            }
            var candidate = new MemberStartRetryCandidate
            {
                Game = game,
                Player = player,
                Save = save,
                Quests = quests,
                Definition = definition,
                Transport = transport,
                Session = session,
            };
            memberStartCandidates[definition.id] = candidate;
            return candidate;
        }

        private void CompleteMemberStartRetryCandidate(MemberStartRetryCandidate candidate)
        {
            if (candidate == null || candidate.Invalidated || candidate.Completed) return;
            candidate.Completed = true;
            if (!string.IsNullOrEmpty(candidate.Definition?.id) &&
                memberStartCandidates.TryGetValue(candidate.Definition.id,
                    out MemberStartRetryCandidate current) && ReferenceEquals(current, candidate))
                memberStartCandidates.Remove(candidate.Definition.id);
        }

        private void InvalidateMemberStartRetryCandidate(MemberStartRetryCandidate candidate)
        {
            if (candidate == null || candidate.Invalidated || candidate.Completed) return;
            candidate.Invalidated = true;
            memberNativeGate.Cancel(candidate.Ticket, candidate);
            memberNativeGate.CancelResendWait(candidate.Definition?.id, start: true,
                candidate, candidate.Save);
            if (!string.IsNullOrEmpty(candidate.Definition?.id) &&
                memberStartCandidates.TryGetValue(candidate.Definition.id,
                    out MemberStartRetryCandidate current) && ReferenceEquals(current, candidate))
                memberStartCandidates.Remove(candidate.Definition.id);
        }

        /// <summary>
        /// Confirms the exact native start target and authenticated owner for a
        /// retained candidate. Any replacement permanently cancels its ticket,
        /// cooldown and any stale callback that still holds the candidate.
        /// </summary>
        private bool IsCurrentMemberStartRetryCandidate(MemberStartRetryCandidate candidate)
        {
            if (candidate == null || candidate.Invalidated || candidate.Completed ||
                string.IsNullOrEmpty(candidate.Definition?.id) ||
                !memberStartCandidates.TryGetValue(candidate.Definition.id,
                    out MemberStartRetryCandidate current) || !ReferenceEquals(current, candidate))
                return false;

            bool currentIdentity = ReferenceEquals(MainGame.me, candidate.Game) &&
                ReferenceEquals(candidate.Game?.save, candidate.Save) &&
                ReferenceEquals(candidate.Game?.player, candidate.Player) &&
                ReferenceEquals(candidate.Save?.quests, candidate.Quests) &&
                ReferenceEquals(SteamP2PManager.Instance, candidate.Transport) &&
                ReferenceEquals(candidate.Transport?.WorldEntryAdmissionSession,
                    candidate.Session) &&
                candidate.Session?.Role == ActorOperationSessionRole.Client &&
                candidate.Session.LocalActorSteamId != 0UL &&
                SteamUser.GetSteamID().m_SteamID == candidate.Session.LocalActorSteamId &&
                (candidate.Sender == null ||
                    HostCommandClientSender.Current == candidate.Sender);
            if (currentIdentity)
            {
                var target = new QuestEventTarget();
                currentIdentity = ReferenceEquals(target.Quests, candidate.Quests) &&
                    target.ContainsDefinitionInCatalog(candidate.Definition.id,
                        candidate.Definition);
            }
            if (currentIdentity) return true;
            InvalidateMemberStartRetryCandidate(candidate);
            return false;
        }

        private void ProcessMemberStartRetryCandidates()
        {
            if (memberStartCandidates.Count == 0) return;
            if (IsHost || !IsOnline)
            {
                var inactiveCandidates = new List<MemberStartRetryCandidate>(
                    memberStartCandidates.Values);
                for (int index = 0; index < inactiveCandidates.Count; index++)
                    InvalidateMemberStartRetryCandidate(inactiveCandidates[index]);
                return;
            }

            object save = CurrentSaveToken();
            var candidates = new List<MemberStartRetryCandidate>(memberStartCandidates.Values);
            for (int index = 0; index < candidates.Count; index++)
            {
                MemberStartRetryCandidate candidate = candidates[index];
                if (candidate == null || string.IsNullOrEmpty(candidate.Definition?.id)) continue;
                string questId = candidate.Definition.id;
                if (!IsCurrentMemberStartRetryCandidate(candidate))
                    continue;

                var target = new QuestEventTarget();
                if (!target.ContainsDefinitionInCatalog(questId, candidate.Definition))
                {
                    // An exact same-id definition that is no longer catalogued
                    // is a replacement, so the old candidate must not migrate.
                    InvalidateMemberStartRetryCandidate(candidate);
                    continue;
                }
                if (!ReferenceEquals(target.Quests, candidate.Quests))
                    continue;

                // An active or already-executed quest proves the native start
                // succeeded elsewhere (for example through a snapshot). Do not
                // send again after its rewards/scripts may already have run.
                if (candidate.Quests.IsQuestCurrent(questId) || candidate.Quests.IsQuestSucced(questId) ||
                    candidate.Quests.IsQuestFaild(questId) || GetExecutedQuests(candidate.Quests).Contains(questId))
                {
                    InvalidateMemberStartRetryCandidate(candidate);
                    continue;
                }

                if (memberNativeGate.TryGetCommittedNativeStart(questId,
                        candidate.Quests, candidate.Definition, queued: false, save,
                        out QuestMemberNativeGate.Ticket committed))
                {
                    if (TryRunNativeQuestLifecycle(committed, out _))
                        CompleteMemberStartRetryCandidate(candidate);
                    // A committed ticket is never converted into a fresh request.
                    // If native is temporarily unable to run it, the exact ticket
                    // remains available to a later native trigger.
                    continue;
                }

                long now = SteamP2PManager.HostCommandNowTicks();
                if (memberNativeGate.IsWaitingFor(questId, start: true, save) ||
                    memberNativeGate.IsInResendWait(questId, start: true, now, save))
                    continue;
                if (memberNativeGate.IsRequestLimitReached(questId, start: true, save))
                {
                    // The host never committed this start in all the requests the session allows. The candidate is
                    // released; a later native trigger is still held quietly, and a commit or a new session starts over.
                    CompleteMemberStartRetryCandidate(candidate);
                    continue;
                }

                HostCommandClientSender sender = HostCommandClientSender.Current;
                if (sender != null && sender.HostSteamId != candidate.Session.HostSteamId)
                    continue;

                // The full shape traversal runs only now that a request is about to be sent, not at every frame of a wait.
                if (!target.IsNativeShapeCurrent())
                    continue;

                // This is a new bounded request for the retained exact native
                // definition, not a queue insertion. Other native quests remain
                // free to run while this candidate waits for arbitration.
                RequestNativeQuestStart(candidate.Quests, candidate.Definition,
                    queued: false, candidate);
            }
        }

        private void RequestNativeQuestStart(QuestSystem quests, QuestDefinition definition,
            bool queued, MemberStartRetryCandidate candidate)
        {
            if (quests == null || definition == null ||
                !TryRequestQuestLifecycle(true, definition.id, false, quests, null, queued,
                    definition, candidate))
                CoopMod.Logger.LogWarning($"{LogPrefix} A quest start was not sent; the native transition was held: quest={definition?.id}");
        }

        /// <summary>
        /// Restores a quest that native removed before reaching this prefix and finishes that native queue step. The
        /// caller captures the outcome before the state is reset; the same QuestState object is retained.
        /// </summary>
        internal bool PutBackStoppedMemberEnd(QuestSystem quests, QuestState state, bool preserveOutcome = false,
            bool verified = true)
        {
            string questId = state?.definition?.id;
            var target = new QuestEventTarget();
            // verified: false is for a call whose bounded shape or catalog check failed on the current save. The exact
            // state is still put back, and its queue step released, so the quest is not dropped and the end flag is not
            // left set; only the save, quest system and session identity are required then.
            if (IsHost || !IsOnline || quests == null || state?.definition == null ||
                !(verified ? target.IsNativeShapeCurrent() : target.IsCurrent()) || !ReferenceEquals(target.Quests, quests) ||
                (verified && !target.ContainsDefinitionInCatalog(questId, state.definition)) ||
                !ReferenceEquals(MainGame.me?.save?.quests, quests))
                return false;
            try
            {
                List<QuestState> current = quests.GetCurrentQuests();
                if (current == null || !target.IsCurrent()) return false;
                QuestState sameId = null;
                bool exactPresent = false;
                for (int index = 0; index < current.Count; index++)
                {
                    QuestState candidate = current[index];
                    if (!string.Equals(candidate?.definition?.id, questId, StringComparison.Ordinal)) continue;
                    if (sameId != null && !ReferenceEquals(candidate, sameId)) return false;
                    sameId = candidate;
                    if (ReferenceEquals(candidate, state)) exactPresent = true;
                }
                if (sameId != null && !exactPresent)
                {
                    // A snapshot or another native path replaced this quest row. Keep that row exactly as it is, but
                    // finish the just-stopped queue step so the replacement's queue is not wedged.
                    quests.OnEndScriptFinished();
                    return false;
                }
                if (!preserveOutcome) state.state = QuestState.State.InProgress;
                if (!exactPresent) current.Add(state);
                quests.OnEndScriptFinished();
                return true;
            }
            catch (Exception ex)
            {
                WarnQuestSnapshot("A stopped quest end could not be put back: " + ex.Message);
                return false;
            }
        }

        /// <summary>Finishes the native start queue step after a member start was stopped at StartQuest.</summary>
        internal bool ClearStoppedMemberStart(QuestSystem quests, bool verified = true)
        {
            var target = new QuestEventTarget();
            if (IsHost || !IsOnline || quests == null || !(verified ? target.IsNativeShapeCurrent() : target.IsCurrent()) ||
                !ReferenceEquals(target.Quests, quests) || !ReferenceEquals(MainGame.me?.save?.quests, quests))
                return false;
            try
            {
                quests.OnStartScriptFinished();
                return target.IsCurrent();
            }
            catch (Exception ex)
            {
                WarnQuestSnapshot("A stopped quest start could not be released: " + ex.Message);
                return false;
            }
        }

        /// <summary>EndQuest stops a member's uncommitted native completion after restoring it to its exact save.</summary>
        internal bool MemberEndQuestPrefix(QuestSystem quests, QuestState state, out bool allowNative)
        {
            allowNative = false;
            if (IsHost || !IsOnline) return true;
            var target = new QuestEventTarget();
            string questId = state?.definition?.id;
            if (state?.definition == null || string.IsNullOrEmpty(questId) ||
                !target.IsNativeShapeCurrent() || !ReferenceEquals(target.Quests, quests) ||
                !target.ContainsDefinitionInCatalog(questId, state.definition))
            {
                if (FirstHeldCallWarning(false, questId))
                    CoopMod.Logger.LogWarning($"{LogPrefix} A native quest end was held because its current save or definition could not be verified: quest={questId}");
                // The call is stopped, but the quest must not be dropped and its end flag must not stay set: put the exact
                // state back and release the queue step when this is the current save's quest system. Nothing is asked.
                PutBackStoppedMemberEnd(quests, state, verified: false);
                return false;
            }
            if (MemberNativeEndCallAllowed(quests, state))
            {
                allowNative = true;
                return true;
            }

            bool succeeded = state?.state == QuestState.State.Succeeded;
            object save = CurrentSaveToken();
            // A host snapshot publishes a new QuestState object for every quest that stays active, so the state native
            // stops here may be a newer object of the quest this member already asked about: follow the request to it.
            RebindWaitingNativeEnd(quests, state, save);
            if (memberNativeGate.TryGetCommittedNativeEnd(questId, quests, state, queued: false, save,
                    out QuestMemberNativeGate.Ticket committed))
            {
                if (committed.CommittedSucceeded != succeeded)
                {
                    // Keep a native terminal outcome that conflicts with the host's verdict. It is never replaced by
                    // a second request or by an observer write to another QuestState with the same id.
                    PutBackStoppedMemberEnd(quests, state, preserveOutcome: true);
                    return false;
                }
                if (memberNativeGate.OpenNativeScope(committed, save) &&
                    memberNativeGate.AllowNativeEndCall(questId, succeeded, quests, state, save))
                {
                    allowNative = true;
                    return true;
                }
                PutBackStoppedMemberEnd(quests, state, preserveOutcome: true);
                return false;
            }

            if (memberNativeGate.TryGetWaitingNativeEnd(questId, quests, state, save,
                    out QuestMemberNativeGate.Ticket pending))
            {
                // A legitimate active->ending migration of the exact ticket is held for its answer. If native reports
                // the opposite outcome, retain that terminal state instead of resetting it or spending the approval.
                PutBackStoppedMemberEnd(quests, state, preserveOutcome: succeeded != pending.Succeeded);
                return false;
            }
            if (memberNativeGate.IsWaitingFor(questId, false, save))
            {
                // Same quest id, different native state: do not let it consume the old state's request or overwrite
                // its outcome. Put it back unchanged if safe, and release the native queue step.
                PutBackStoppedMemberEnd(quests, state, preserveOutcome: true);
                return false;
            }

            bool restored = PutBackStoppedMemberEnd(quests, state);
            if (!restored) return false;
            bool sent = TryRequestQuestLifecycle(false, questId, succeeded, quests, state,
                queued: false);
            if (!sent)
                CoopMod.Logger.LogWarning($"{LogPrefix} A quest end was not sent; the native transition was held: quest={questId}");
            return false;
        }

        /// <summary>
        /// Moves the waiting end request of this quest onto the state native just stopped, when that state is the same
        /// quest as the one the request was bound to: the same QuestSystem and catalog definition, the bound object gone
        /// from every native list (a snapshot replaced it), and no other row of the quest. Anything else leaves the
        /// request bound to its own object.
        /// </summary>
        private void RebindWaitingNativeEnd(QuestSystem quests, QuestState state, object save)
        {
            string questId = state?.definition?.id;
            if (!memberNativeGate.TryGetWaitingEndOfQuest(questId, quests, save, out QuestMemberNativeGate.Ticket pending) ||
                !(pending.NativeQuestState is QuestState bound) || ReferenceEquals(bound, state) ||
                !ReferenceEquals(bound.definition, state.definition))
                return;
            var target = new QuestEventTarget();
            if (!target.TryLocateNativeEndState(quests, state, out QuestState row, out _, out _, out _, out bool replaced) ||
                replaced || row != null)
                return;
            memberNativeGate.RebindNativeEnd(pending, quests, bound, state, save);
        }

        /// <summary>The EndQuest prefix allows only the exact state captured by the current ticket.</summary>
        internal bool MemberNativeEndCallAllowed(QuestSystem quests, QuestState state)
        {
            bool succeeded = state?.state == QuestState.State.Succeeded;
            if (IsHost || !IsOnline || state?.definition == null) return false;
            object save = CurrentSaveToken();
            string questId = state.definition.id;
            if (memberNativeGate.AllowNativeEndCall(questId, succeeded, quests, state, save)) return true;
            if (!memberNativeGate.TryGetCommittedNativeEnd(questId, quests, state, queued: false, save,
                    out QuestMemberNativeGate.Ticket committed) ||
                committed.CommittedSucceeded != succeeded ||
                !memberNativeGate.OpenNativeScope(committed, save))
                return false;
            return memberNativeGate.AllowNativeEndCall(questId, succeeded, quests, state, save);
        }

        internal void CloseMemberNativeEndScope(QuestSystem quests, QuestState state)
        {
            memberNativeGate.CloseNativeScope();
        }

        /// <summary>
        /// Reports whether the host's announcement of this quest is the member's own request's, and so is not applied
        /// here. It is decided before the observer handler would run; the sequence has already moved. A host never absorbs.
        /// </summary>
        partial void AbsorbActingMemberAnnouncement(QuestEvent incoming, Action<bool> absorbed)
        {
            bool own = !IsHost && memberNativeGate.AbsorbAnnouncement(incoming.Id,
                incoming.Subtype == SubQuestStart, incoming.Succeeded, CurrentSaveToken());
            absorbed(own);
            if (!own && memberStartCandidates.TryGetValue(incoming.Id,
                    out MemberStartRetryCandidate candidate))
                InvalidateMemberStartRetryCandidate(candidate);
        }

        /// <summary>
        /// Asks the host to set one task the local game has just set. The native set has already run here; nothing
        /// waits for the host. False when nothing was sent, which leaves the local set in place and logs why. A
        /// remote apply, or a game that is not online, sends nothing.
        /// </summary>
        internal bool TryRequestTaskState(string npcId, string taskId, int nativeState)
        {
            if (!IsOnline || IsHost || IsApplyingRemoteChange || GlobalRemoteApplyActive ||
                handlingFullSnapshot || capturingFullSnapshot || dispatchingFullSnapshot ||
                handlingQuestEvent || dispatchingQuestEvent)
                return false;
            if (!QuestTaskPolicy.TryFromNative(nativeState, out QuestTaskState state))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} A task state was not sent to the host: npc={npcId}, task={taskId}, state={nativeState}");
                return false;
            }

            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null || string.IsNullOrEmpty(npcId) || string.IsNullOrEmpty(taskId))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} A task state was not sent to the host: npc={npcId}, task={taskId}");
                return false;
            }

            bool sent = QuestTaskStateMemberRequests.TrySend(
                sender,
                message => transport.SendHostCommandRequestFromClient(sender.HostSteamId, message),
                SteamP2PManager.HostCommandNowTicks,
                npcId,
                taskId,
                state,
                KnownTaskRevision(npcId, taskId),
                0,
                report => ReportTaskStateAnswer(npcId, taskId, report),
                out HostCommandClientFailure failure);
            if (!sent)
                CoopMod.Logger.LogWarning($"{LogPrefix} A task state was not sent to the host: npc={npcId}, task={taskId}, failure={failure}");
            return sent;
        }

        /// <summary>
        /// What one answer to a task request means here. The revision is kept for the next request. A committed answer
        /// is applied by the host's announcement, which the local game already matches. A refusal changes nothing: the
        /// local set stays on this player's screen, and the log says so.
        /// </summary>
        private void ReportTaskStateAnswer(string npcId, string taskId, QuestLifecycleMemberReport report)
        {
            if (report.Answered)
                RememberTaskRevision(npcId, taskId, report.Revision);
            if (report.Retrying)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} The host refused a task state as stale; it is resent once on the host's revision: npc={npcId}, task={taskId}");
                return;
            }
            if (report.Committed)
                return;
            if (!report.Answered)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} The host gave no answer to a task state: npc={npcId}, task={taskId}");
                return;
            }
            if (report.Dropped)
                CoopMod.Logger.LogWarning($"{LogPrefix} The host refused a task state as stale twice; it is dropped: npc={npcId}, task={taskId}");
            else
                CoopMod.Logger.LogInfo($"{LogPrefix} The host refused a task state; the local state stays: npc={npcId}, task={taskId}, answer={report.Answer}");
        }

        /// <summary>The task revision this member sends: the one the host last gave it, or zero for a task with no row.</summary>
        internal ulong KnownTaskRevision(string npcId, string taskId)
        {
            return knownTaskRevisions.TryGetValue(TaskKey(npcId, taskId), out ulong revision) ? revision : 0UL;
        }

        private void RememberTaskRevision(string npcId, string taskId, ulong revision)
        {
            string key = TaskKey(npcId, taskId);
            if (revision == 0UL)
            {
                knownTaskRevisions.Remove(key);
                return;
            }
            if (!knownTaskRevisions.ContainsKey(key) && knownTaskRevisions.Count >= MaximumKnownTaskRevisions)
                return;
            knownTaskRevisions[key] = revision;
        }

        private static string TaskKey(string npcId, string taskId)
        {
            return npcId + "\u001f" + taskId;
        }

        partial void RequestQuestLifecycleFromMember(bool start, string questId, bool succeeded, Action<bool> reportSent)
        {
            reportSent(TryRequestQuestLifecycle(start, questId, succeeded));
        }

        /// <summary>
        /// Sends the host the request for a start or an end the local game would run. The caller has already stopped
        /// the native call. False when the request could not be sent (no sender, no heads, an encoding fault); nothing
        /// is applied anywhere then.
        /// </summary>
        private bool TryRequestQuestLifecycle(bool start, string questId, bool succeeded)
        {
            return TryRequestQuestLifecycle(start, questId, succeeded, null, null, false);
        }

        private bool TryRequestQuestLifecycle(bool start, string questId, bool succeeded,
            QuestSystem nativeQuestSystem, QuestState nativeQuestState, bool queued,
            QuestDefinition nativeQuestDefinition = null,
            MemberStartRetryCandidate startCandidate = null)
        {
            string kind = start ? "quest start" : "quest end";
            object save = CurrentSaveToken();
            long now = SteamP2PManager.HostCommandNowTicks();
            if (string.IsNullOrEmpty(questId))
                return false;
            if (memberNativeGate.IsWaitingFor(questId, start, save) ||
                memberNativeGate.IsInResendWait(questId, start, now, save) ||
                memberNativeGate.IsRequestLimitReached(questId, start, save))
                return true;

            var route = start ? QuestLifecycleCommandRoute.Start : QuestLifecycleCommandRoute.End;
            QuestLifecycleOutcome outcome = start
                ? QuestLifecycleOutcome.None
                : succeeded ? QuestLifecycleOutcome.Success : QuestLifecycleOutcome.Failure;
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null || string.IsNullOrEmpty(questId))
            {
                memberNativeGate.NoteNotCommitted(questId, start, now, save, startCandidate);
                CoopMod.Logger.LogWarning($"{LogPrefix} A {kind} was not sent to the host: quest={questId}");
                return false;
            }

            QuestMemberNativeGate.Ticket ticket = memberNativeGate.Begin(questId, start, succeeded, save);
            if (ticket == null)
            {
                memberNativeGate.NoteNotCommitted(questId, start, now, save, startCandidate);
                CoopMod.Logger.LogWarning($"{LogPrefix} A {kind} was not sent: a request for the quest is already waiting or no save is loaded: quest={questId}");
                return false;
            }

            if (startCandidate != null &&
                (!start || !IsCurrentMemberStartRetryCandidate(startCandidate)))
            {
                memberNativeGate.Cancel(ticket, startCandidate);
                return false;
            }

            if (start && nativeQuestSystem != null && nativeQuestDefinition != null &&
                !memberNativeGate.BindNativeStart(ticket, nativeQuestSystem, nativeQuestDefinition,
                    queued, startCandidate))
            {
                memberNativeGate.Cancel(ticket, startCandidate, keepResendWait: true);
                memberNativeGate.NoteNotCommitted(questId, start, now, save, startCandidate);
                CoopMod.Logger.LogWarning($"{LogPrefix} A quest start was not sent; its native transition could not be bound: quest={questId}");
                return false;
            }

            if (startCandidate != null)
            {
                if (!IsCurrentMemberStartRetryCandidate(startCandidate))
                {
                    memberNativeGate.Cancel(ticket, startCandidate);
                    return false;
                }
                startCandidate.Ticket = ticket;
                startCandidate.Sender = sender;
            }

            if (!start && nativeQuestSystem != null &&
                !memberNativeGate.BindNativeEnd(ticket, nativeQuestSystem, nativeQuestState, queued))
            {
                memberNativeGate.Cancel(ticket, startCandidate, keepResendWait: true);
                memberNativeGate.NoteNotCommitted(questId, start, now, save, startCandidate);
                CoopMod.Logger.LogWarning($"{LogPrefix} A quest end was not sent; its native transition could not be bound: quest={questId}");
                return false;
            }

            bool sent = QuestLifecycleMemberRequests.TrySend(
                sender,
                message => transport.SendHostCommandRequestFromClient(sender.HostSteamId, message),
                SteamP2PManager.HostCommandNowTicks,
                route,
                questId,
                KnownQuestRevision(questId),
                outcome,
                0,
                report => ReportQuestLifecycleAnswer(ticket, report, startCandidate),
                out HostCommandClientFailure failure,
                stillCurrent: startCandidate == null ? null :
                    () => IsCurrentMemberStartRetryCandidate(startCandidate) &&
                        ReferenceEquals(startCandidate.Ticket, ticket));
            if (!sent)
            {
                memberNativeGate.Cancel(ticket, startCandidate, keepResendWait: true);
                if (startCandidate != null &&
                    (startCandidate.Invalidated || startCandidate.Completed))
                    return false;
                memberNativeGate.NoteNotCommitted(questId, start, now, save, startCandidate);
                if (startCandidate != null && ReferenceEquals(startCandidate.Ticket, ticket))
                {
                    startCandidate.Ticket = ticket;
                    startCandidate.Sender = null;
                }
                CoopMod.Logger.LogWarning($"{LogPrefix} A {kind} was not sent to the host: quest={questId} failure={failure}");
            }
            else
            {
                // The count bounds the requests (and their session receipts) for a quest the host never commits.
                int requestsMade = memberNativeGate.NoteRequestSent(questId, start, save);
                if (requestsMade >= QuestMemberNativeGate.MaximumRequestsPerQuestDirection)
                    CoopMod.Logger.LogInfo($"{LogPrefix} The host has not committed a {kind} in {requestsMade} requests; it is not asked again this session unless the host moves the quest: quest={questId}");
            }
            return sent;
        }

        /// <summary>
        /// What one answer of the host means here. Each answer that names a revision is kept for the next request. A
        /// committed answer is applied by the host's announcement, not here. A stale answer that is resent is only
        /// logged. A refusal and a dropped stale answer are logged and change nothing on screen.
        /// </summary>
        private void ReportQuestLifecycleAnswer(QuestMemberNativeGate.Ticket ticket,
            QuestLifecycleMemberReport report,
            MemberStartRetryCandidate startCandidate = null)
        {
            string questId = ticket.QuestId;
            bool start = ticket.Start;
            string kind = start ? "quest start" : "quest end";
            if (startCandidate != null &&
                (!ReferenceEquals(ticket.NativeStartLifetime, startCandidate) ||
                 !ReferenceEquals(startCandidate.Ticket, ticket) ||
                 !IsCurrentMemberStartRetryCandidate(startCandidate)))
            {
                InvalidateMemberStartRetryCandidate(startCandidate);
                return;
            }
            object save = CurrentSaveToken();
            bool waiting = memberNativeGate.IsWaiting(ticket, save);
            if (report.Answered && report.Revision != 0UL && waiting)
                RememberQuestRevision(questId, report.Revision);
            if (report.Retrying)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} The host refused a {kind} as stale; it is resent once on the host's revision: quest={questId}");
                return;
            }
            if (!waiting)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} An answer to a {kind} that is no longer waiting applies nothing: the session or save changed, or it repeats an answer: quest={questId}");
                return;
            }
            switch (memberNativeGate.Answer(ticket, report.Answered, report.Committed, report.State, save))
            {
                case QuestMemberNativeGate.AnswerStep.RunNative:
                    if (TryRunNativeQuestLifecycle(ticket, out bool nativeCalled))
                    {
                        if (start) CompleteMemberStartRetryCandidate(startCandidate);
                        return;
                    }
                    if (nativeCalled)
                    {
                        // The exact native state remains eligible for its ordinary queue path, or its local outcome
                        // conflicts with the host. Do not apply an observer write over that state.
                        CoopMod.Logger.LogWarning($"{LogPrefix} The host committed a {kind}, but the local native state did not finish it: quest={questId}");
                        return;
                    }
                    if (startCandidate != null &&
                        !IsCurrentMemberStartRetryCandidate(startCandidate))
                        return;
                    if (start) CompleteMemberStartRetryCandidate(startCandidate);
                    // The exact request target is gone and no same-id replacement exists. Apply the committed state
                    // once through the observer path so an already-applied snapshot remains idempotent.
                    CoopMod.Logger.LogWarning($"{LogPrefix} The host committed a {kind}, but the local native call could not run; applying the commit on the observer path: quest={questId}");
                    if (!TryApplyObserverQuestLifecycle(start, questId, ticket.CommittedSucceeded))
                        CoopMod.Logger.LogWarning($"{LogPrefix} The host's commit of a {kind} was not applied here: quest={questId}");
                    return;
                case QuestMemberNativeGate.AnswerStep.ApplyHeldAnnouncement:
                    if (start) CompleteMemberStartRetryCandidate(startCandidate);
                    CoopMod.Logger.LogInfo($"{LogPrefix} The host did not commit the {kind} of this member; its announcement of the quest is applied: quest={questId}");
                    if (!TryApplyObserverQuestLifecycle(start, questId, ticket.HeldSucceeded))
                        CoopMod.Logger.LogWarning($"{LogPrefix} The host's announcement of a {kind} was not applied here: quest={questId}");
                    return;
            }
            if (report.Committed)
            {
                // A committed end whose state names no outcome: no native call; the announcement applies on the observer path.
                CoopMod.Logger.LogWarning($"{LogPrefix} The host committed a {kind} with no usable outcome (state={report.State}); the local game runs nothing: quest={questId}");
                return;
            }
            // Refusal, silence, a failed send, or a dropped stale retry all leave the native quest unchanged. The next
            // attempt is bounded by an exponentially growing wait in the same save and session.
            memberNativeGate.NoteNotCommitted(questId, start,
                SteamP2PManager.HostCommandNowTicks(), save, startCandidate);
            if (!report.Answered)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} The host gave no answer to a {kind}: quest={questId}");
                return;
            }
            // The host answered and refused. A timer does not ask it again: the next native trigger of the quest
            // re-arms a start, after the wait above, and the quest check asks for an end again after that wait.
            if (start) CompleteMemberStartRetryCandidate(startCandidate);
            if (report.Dropped)
                CoopMod.Logger.LogWarning($"{LogPrefix} The host refused a {kind} as stale twice; it is dropped: quest={questId}");
            else
                CoopMod.Logger.LogInfo($"{LogPrefix} The host refused a {kind}: quest={questId} answer={report.Answer}");
        }

        /// <summary>
        /// Runs the native start or end of this member's committed request, once. The scope opens only for the settled
        /// request of the current session and save; the prefix lets exactly that one call through, and the scope is
        /// closed in a finally. The target is checked first, and an end runs with the outcome the request carried (the
        /// host committed that outcome). The native postfixes then do the member's local work; they send nothing,
        /// because a member sends no legacy quest frame. <paramref name="nativeCalled"/> is true when an exact state
        /// was found but the ordinary native queue must finish it later, or its outcome conflicts with the verdict.
        /// </summary>
        private bool TryRunNativeQuestLifecycle(QuestMemberNativeGate.Ticket ticket, out bool nativeCalled)
        {
            nativeCalled = false;
            MemberStartRetryCandidate startCandidate = ticket?.Start == true
                ? ticket.NativeStartLifetime as MemberStartRetryCandidate
                : null;
            if (ticket?.Start == true && ticket.NativeQuestDefinition != null &&
                (startCandidate == null || !ReferenceEquals(startCandidate.Ticket, ticket) ||
                 !ReferenceEquals(ticket.NativeQuestSystem, startCandidate.Quests) ||
                 !ReferenceEquals(ticket.NativeQuestDefinition, startCandidate.Definition) ||
                 !IsCurrentMemberStartRetryCandidate(startCandidate)))
                return false;
            if (!memberNativeGate.OpenNativeScope(ticket, CurrentSaveToken()))
                return false;
            try
            {
                if (IsHost || !IsOnline)
                    return false;
                var target = new QuestEventTarget();
                QuestSystem quests = target.Quests;
                if (quests == null || !target.IsNativeShapeCurrent())
                    return false;

                string questId = ticket.QuestId;
                if (ticket.Start)
                {
                    QuestDefinition definition = ticket.NativeQuestDefinition as QuestDefinition;
                    if (!ReferenceEquals(ticket.NativeQuestSystem, quests) || definition == null ||
                        !string.Equals(definition.id, questId, StringComparison.Ordinal) ||
                        !target.ContainsDefinitionInCatalog(questId, definition) ||
                        quests.IsQuestCurrent(questId) || quests.IsQuestSucced(questId) || quests.IsQuestFaild(questId))
                        return false;
                    if (startCandidate != null &&
                        (!ReferenceEquals(startCandidate.Ticket, ticket) ||
                         !IsCurrentMemberStartRetryCandidate(startCandidate)))
                        return false;
                    nativeCalled = true;
                    quests.StartQuest(definition);
                    return quests.IsQuestCurrent(questId);
                }

                QuestState nativeState = ticket.NativeQuestState as QuestState;
                if (!ReferenceEquals(ticket.NativeQuestSystem, quests) || nativeState?.definition == null ||
                    !string.Equals(nativeState.definition.id, questId, StringComparison.Ordinal) ||
                    !target.ContainsDefinitionInCatalog(questId, nativeState.definition) ||
                    !target.TryLocateNativeEndState(quests, nativeState, out QuestState currentRow, out bool inActive,
                        out bool inEnding, out bool endingTail, out bool replaced))
                {
                    // More than one row of the quest, or a row of another definition object, is a replacement.
                    // Preserve it and do not fall through to an observer write that would mutate it by id.
                    nativeCalled = true;
                    return false;
                }
                if (replaced)
                {
                    nativeCalled = true;
                    return false;
                }
                if (currentRow != null && !ReferenceEquals(currentRow, nativeState))
                {
                    // A host snapshot publishes a new QuestState object for every quest that stays active. It is the same
                    // quest (this QuestSystem, this catalog definition, the only row of the quest), so the request
                    // follows it, and the end runs on the member's current row. The one-use approval moves with it.
                    if (!memberNativeGate.RebindNativeEnd(ticket, quests, nativeState, currentRow, CurrentSaveToken()))
                    {
                        nativeCalled = true;
                        return false;
                    }
                    nativeState = currentRow;
                }

                QuestState.State committedState = ticket.CommittedSucceeded
                    ? QuestState.State.Succeeded
                    : QuestState.State.Failed;
                if (inActive)
                {
                    // The same state can have legitimately moved back to the active list after the earlier stop.
                    // Resume it only while it is still in progress; a terminal local outcome belongs to the native
                    // state and is never overwritten by the host callback.
                    if (nativeState.state != QuestState.State.InProgress)
                    {
                        nativeCalled = true;
                        return false;
                    }
                    nativeCalled = true;
                    quests.ForceQuestEnd(questId, ticket.CommittedSucceeded);
                    return !target.ContainsNativeEndState(quests, nativeState, queued: false, requireTail: false) &&
                        (ticket.CommittedSucceeded ? quests.IsQuestSucced(questId) : quests.IsQuestFaild(questId));
                }
                if (inEnding)
                {
                    if (nativeState.state != committedState)
                    {
                        nativeCalled = true;
                        return false;
                    }
                    // Leave an exact migrated state in native's queue while another script is busy or an earlier
                    // ending is ahead of it. ProcessNextEndingQuest will encounter this ticket's identity later; its
                    // EndQuest prefix opens this same one-use approval.
                    if (!endingTail || (quests.starting_quests_in_progress && quests.ending_quests_in_progress))
                    {
                        nativeCalled = true;
                        return false;
                    }
                    nativeCalled = true;
                    quests.ProcessNextEndingQuest();
                    return !target.ContainsNativeEndState(quests, nativeState, queued: true, requireTail: false) &&
                        (ticket.CommittedSucceeded ? quests.IsQuestSucced(questId) : quests.IsQuestFaild(questId));
                }
                if (ticket.CommittedSucceeded ? quests.IsQuestSucced(questId) : quests.IsQuestFaild(questId))
                    return true; // A snapshot already published the committed terminal state.
                return false; // The exact state disappeared; observer apply is safe only when no replacement exists.
            }
            catch (Exception ex)
            {
                WarnQuestSnapshot("Member quest lifecycle native call stopped: " + ex.Message);
                return false;
            }
            finally
            {
                memberNativeGate.CloseNativeScope();
            }
        }

        /// <summary>The revision this member sends for the quest: the one the host last gave it, or the declared one.</summary>
        internal ulong KnownQuestRevision(string questId)
        {
            return knownQuestRevisions.TryGetValue(questId, out ulong revision) ? revision : DeclaredQuestRevision;
        }

        private void RememberQuestRevision(string questId, ulong revision)
        {
            if (revision == 0UL || string.IsNullOrEmpty(questId))
                return;
            if (!knownQuestRevisions.ContainsKey(questId) && knownQuestRevisions.Count >= MaximumKnownQuestRevisions)
                return;
            knownQuestRevisions[questId] = revision;
        }
    }
}
