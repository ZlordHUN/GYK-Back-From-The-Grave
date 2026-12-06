using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Protocol 66 craft container delta (part b). The portable cores decide: CraftContainerDeltaSequencer (the crafter's
    // order), CraftContainerDeltaHostCore (the host's check and apply) and CraftContainerDeltaPolicy (the rules). This
    // partial only reads the ledger and the native state, captures counts through CraftContainerDeltaHooks and sends the
    // frames. The consume starts at the native start (StartCustody.cs) and goes out only after the start claim; the
    // produce starts at the native finish (CraftSync.CompletionObservation.cs) and goes out only after the completion.
    public partial class CraftSync
    {
        private readonly CraftContainerHoldTable craftContainerHolds =
            new CraftContainerHoldTable(SharedContainerHoldRegistry.Production);
        private readonly CraftContainerDeltaHostCore hostCore = new CraftContainerDeltaHostCore();
        private readonly Dictionary<string, string> craftContainerKeysByOperation = new Dictionary<string, string>(StringComparer.Ordinal);
        private CraftContainerDeltaSequencer craftContainerSequencer;
        private int craftContainerKeyCounter;
        private LocalCraftCompletion lastContainerDeltaCompletion;
        private ushort lastContainerDeltaIteration;

        private CraftContainerDeltaSequencer ContainerDeltaSequencer => craftContainerSequencer ??
            (craftContainerSequencer = new CraftContainerDeltaSequencer(craftContainerHolds, new CraftContainerDeltaWire(this)));

        private sealed class CraftContainerDeltaWire : ICraftContainerDeltaTransport
        {
            private readonly CraftSync owner;

            internal CraftContainerDeltaWire(CraftSync receiver)
            {
                owner = receiver;
            }

            public bool SendRequest(CraftContainerDeltaRequest request) => owner.SendContainerDeltaRequest(request);

            public void RestoreLocal(IList<CraftContainerEntry> inverse) => CraftContainerDeltaHooks.RestoreLocal(inverse);
        }

        /// <summary>A session change or a peer leaving: every craft hold ends and the answer map is forgotten, nothing is restored.</summary>
        private void ResetContainerDeltaSession()
        {
            craftContainerKeysByOperation.Clear();
            craftContainerHolds.Clear();
            hostCore.Clear();
            if (craftContainerSequencer != null) craftContainerSequencer.Clear();
        }

        private string NextContainerDeltaKey(string prefix) => prefix + "#" + (++craftContainerKeyCounter).ToString();

        // ── Crafter: the start ──────────────────────────────────────────────────────────

        /// <summary>Holds the station's shared containers from the native start (the prefix of the start patch).</summary>
        internal void BeginContainerDeltaStart(NativeStartCustody state)
        {
            if (state == null || state.Receiver == null || IsHost || !IsOnline || !IsSyncEnabled ||
                !CraftContainerDeltaHooks.IsBound) return;
            try
            {
                List<long> uids = SharedContainersOf(state.UniqueId);
                if (uids == null || uids.Count == 0) return;
                string key = NextContainerDeltaKey("container-start");
                if (!ContainerDeltaSequencer.BeginStart(key, uids, Time.realtimeSinceStartup)) return;
                state.ContainerDeltaKey = key;
                state.ContainerDeltaUids = uids;
                state.ContainerDeltaBefore = CaptureContainerDeltaCounts(uids);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[CraftSync] The container hold at the native start failed: " + ex.GetType().Name);
            }
        }

        /// <summary>The start did not commit, or committed without a job: the hold ends and nothing is sent or restored.</summary>
        internal void ReleaseContainerDeltaStart(NativeStartCustody state)
        {
            if (state == null || state.ContainerDeltaKey == null) return;
            ContainerDeltaSequencer.StartFailed(state.ContainerDeltaKey);
            state.ContainerDeltaKey = null;
        }

        /// <summary>
        /// The committed start has been announced (NotifyLocalCraftStarted sends the claim first, on the ordered lane). The
        /// consume is planned from the before and after counts and sent after that claim.
        /// </summary>
        internal void FinishContainerDeltaStart(NativeStartCustody state)
        {
            if (state == null || state.ContainerDeltaKey == null) return;
            string key = state.ContainerDeltaKey;
            state.ContainerDeltaKey = null;
            try
            {
                WorldGameObject station = state.Target?.Wgo;
                if (station == null || !startedHere.TryGetValue(state.UniqueId, out StartedJob started))
                {
                    ContainerDeltaSequencer.StartFailed(key);
                    return;
                }
                List<CraftContainerEntry> plan = PlanContainerDelta(state.ContainerDeltaUids,
                    state.ContainerDeltaBefore, CaptureContainerDeltaCounts(state.ContainerDeltaUids));
                var removes = new List<CraftContainerEntry>();
                foreach (CraftContainerEntry entry in plan) if (entry.Remove) removes.Add(entry);
                ulong operationId = JobOperationOf(state.UniqueId, state.RecipeId);
                ContainerDeltaSequencer.MarkStartClaimSent(key);
                if (operationId == 0UL || removes.Count == 0)
                {
                    ContainerDeltaSequencer.StartFailed(key);
                    return;
                }
                craftContainerKeysByOperation[CraftContainerDeltaSequencer.LocalKey(operationId, 0)] = key;
                var identity = new CraftContainerDeltaRequest
                {
                    OperationId = operationId,
                    Iteration = 0,
                    LeaseRevision = started.LeaseRevision,
                    CraftId = state.RecipeId,
                    UniqueId = state.UniqueId,
                    ObjId = station.obj_id ?? string.Empty,
                    CustomTag = station.custom_tag ?? string.Empty,
                    PosX = station.transform.position.x,
                    PosY = station.transform.position.y,
                    PosZ = station.transform.position.z,
                };
                if (!ContainerDeltaSequencer.SendConsume(key, identity, removes))
                    craftContainerKeysByOperation.Remove(CraftContainerDeltaSequencer.LocalKey(operationId, 0));
            }
            catch (Exception ex)
            {
                ContainerDeltaSequencer.StartFailed(key);
                CoopMod.Logger.LogWarning("[CraftSync] The container consume was not sent: " + ex.GetType().Name);
            }
        }

        // ── Crafter: the finish ─────────────────────────────────────────────────────────

        /// <summary>Holds the station's shared containers from the native finish (the start of the completion scope).</summary>
        internal void BeginContainerDeltaFinish(NativeCraftCompletionScope scope)
        {
            if (scope == null || scope.Completion == null || IsHost || !IsOnline || !IsSyncEnabled ||
                !CraftContainerDeltaHooks.IsBound) return;
            try
            {
                List<long> uids = SharedContainersOf(scope.Completion.UniqueId);
                if (uids == null || uids.Count == 0) return;
                string key = NextContainerDeltaKey("container-finish");
                if (!ContainerDeltaSequencer.BeginFinish(key, uids, Time.realtimeSinceStartup)) return;
                scope.ContainerDeltaKey = key;
                scope.ContainerDeltaUids = uids;
                scope.ContainerDeltaBefore = CaptureContainerDeltaCounts(uids);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[CraftSync] The container hold at the native finish failed: " + ex.GetType().Name);
            }
        }

        /// <summary>
        /// The native finish ended. The produce is sent only when the completion went out during it (the host reserves the
        /// completion on the same ordered lane first). Otherwise the hold ends and nothing is sent.
        /// </summary>
        internal void FinishContainerDeltaFinish(NativeCraftCompletionScope scope, bool ranOriginal)
        {
            if (scope == null || scope.ContainerDeltaKey == null) return;
            string key = scope.ContainerDeltaKey;
            scope.ContainerDeltaKey = null;
            LocalCraftCompletion completion = scope.Completion;
            try
            {
                if (!ranOriginal || completion == null || !ReferenceEquals(lastContainerDeltaCompletion, completion))
                {
                    ContainerDeltaSequencer.FinishNotSent(key);
                    return;
                }
                List<CraftContainerEntry> plan = PlanContainerDelta(scope.ContainerDeltaUids,
                    scope.ContainerDeltaBefore, CaptureContainerDeltaCounts(scope.ContainerDeltaUids));
                var adds = new List<CraftContainerEntry>();
                foreach (CraftContainerEntry entry in plan) if (!entry.Remove) adds.Add(entry);
                ContainerDeltaSequencer.MarkCompletionSent(key);
                if (adds.Count == 0)
                {
                    ContainerDeltaSequencer.FinishNotSent(key);
                    return;
                }
                ushort iteration = lastContainerDeltaIteration;
                craftContainerKeysByOperation[CraftContainerDeltaSequencer.LocalKey(completion.OperationId, iteration)] = key;
                var identity = new CraftContainerDeltaRequest
                {
                    OperationId = completion.OperationId,
                    Iteration = iteration,
                    LeaseRevision = completion.LeaseRevision,
                    CraftId = completion.CraftId,
                    UniqueId = completion.UniqueId,
                    ObjId = completion.ObjId ?? string.Empty,
                    CustomTag = completion.CustomTag ?? string.Empty,
                    PosX = completion.Position.x,
                    PosY = completion.Position.y,
                    PosZ = completion.Position.z,
                };
                if (!ContainerDeltaSequencer.SendProduce(key, identity, adds))
                    craftContainerKeysByOperation.Remove(CraftContainerDeltaSequencer.LocalKey(completion.OperationId, iteration));
            }
            catch (Exception ex)
            {
                ContainerDeltaSequencer.FinishNotSent(key);
                CoopMod.Logger.LogWarning("[CraftSync] The container produce was not sent: " + ex.GetType().Name);
            }
        }

        /// <summary>An aborted completion sends nothing and ends its hold without restoring.</summary>
        internal void ReleaseContainerDeltaFinish(NativeCraftCompletionScope scope)
        {
            if (scope == null || scope.ContainerDeltaKey == null) return;
            ContainerDeltaSequencer.FinishNotSent(scope.ContainerDeltaKey);
            scope.ContainerDeltaKey = null;
        }

        // ── Crafter: the send and the answer ─────────────────────────────────────────────

        private bool SendContainerDeltaRequest(CraftContainerDeltaRequest request)
        {
            if (request == null || !TryCaptureCraftSessionContext(CSteamID.Nil, out CraftSnapshotContext context, authenticate: false))
                return false;
            return SendContainerDeltaFrame(context, sequence => CraftContainerDeltaCodec.TryEncodeRequest(sequence,
                request.OperationId, request.Iteration, request.LeaseRevision, request.CraftId, request.UniqueId,
                request.ObjId, request.CustomTag, request.PosX, request.PosY, request.PosZ, request.Kind, request.Entries,
                out byte[] body) ? body : null, CraftContainerDeltaCodec.SubRequest);
        }

        // ── Receive ─────────────────────────────────────────────────────────────────────

        /// <summary>Receive dispatch for subtypes 12 and 13, after the session and the sender are captured and authorized.</summary>
        private void HandleContainerDelta(CSteamID senderID, byte[] body, CraftSnapshotContext context)
        {
            if (!CraftContainerDeltaCodec.TryDecode(body, out CraftContainerDelta frame)) return;
            if (frame.Subtype == CraftContainerDeltaCodec.SubRequest)
            {
                if (IsHost) HandleContainerDeltaRequest(senderID, frame, context);
                return;
            }
            if (!IsHost) HandleContainerDeltaAnswer(senderID, frame);
        }

        private void HandleContainerDeltaRequest(CSteamID senderID, CraftContainerDelta frame, CraftSnapshotContext context)
        {
            ICraftContainerStore store = CraftContainerDeltaHooks.Store;
            if (store == null || !CraftContainerDeltaHooks.IsBound) return;
            ulong sender = senderID.m_SteamID;
            CraftContainerDeltaAnswer answer = hostCore.Receive(sender, IsHost, sender == LocalSteamId,
                true, frame, request => BuildContainerDeltaFacts(sender, request, context), store);
            SendContainerDeltaFrame(context, sequence => CraftContainerDeltaCodec.TryEncodeAnswer(sequence,
                answer.OperationId, answer.Iteration, answer.TargetSteamId, answer.Outcome, answer.Refusal,
                out byte[] body) ? body : null, CraftContainerDeltaCodec.SubAnswer);
        }

        private void HandleContainerDeltaAnswer(CSteamID senderID, CraftContainerDelta frame)
        {
            if (frame.TargetSteamId != LocalSteamId) return;
            string operationKey = CraftContainerDeltaSequencer.LocalKey(frame.OperationId, frame.Iteration);
            if (!craftContainerKeysByOperation.TryGetValue(operationKey, out string key)) return;
            craftContainerKeysByOperation.Remove(operationKey);
            ContainerDeltaSequencer.Answer(key, frame.Outcome == CraftContainerDeltaCodec.OutcomeApplied);
        }

        /// <summary>The host's ledger facts for one request, read after the session and sender check and the once-only check.</summary>
        private CraftContainerDeltaFacts BuildContainerDeltaFacts(ulong sender, CraftContainerDelta request,
            CraftSnapshotContext context)
        {
            ICraftContainerStore store = CraftContainerDeltaHooks.Store;
            var identity = new CraftStateEntry
            {
                UniqueId = request.UniqueId, ObjId = request.ObjId, CustomTag = request.CustomTag,
                PosX = request.PosX, PosY = request.PosY, PosZ = request.PosZ,
            };
            if (!TryResolveCraftEventTarget(context, identity, out WorldGameObject wgo, out _, out _)) return null;
            long uniqueId = wgo != null ? wgo.unique_id : request.UniqueId;
            var facts = new CraftContainerDeltaFacts
            {
                SenderSteamId = sender,
                JobLeaseRevision = request.LeaseRevision,
                BoundStart = startOperations.IsBound(request.OperationId, uniqueId, request.CraftId),
                Completed = request.Kind == CraftContainerDeltaCodec.KindProduce &&
                    context.Sequences.CompletionReplay.Contains(new CraftCompletionReplayKey(sender, uniqueId,
                        request.LeaseRevision, request.CraftId, request.OperationId, request.Iteration)),
                StationZoneId = CraftContainerDeltaHooks.ZoneOf(uniqueId) ?? string.Empty,
                ResolveContainer = uid => store.Resolve(uid),
            };
            if (jobPayers.TryGetValue(uniqueId, out JobPayer job) && job != null &&
                job.RecipeId == request.CraftId && job.OperationId == request.OperationId)
                facts.PayerSteamId = job.Payer;
            if (remoteCraftAuthority.TryGetValue(uniqueId, out ulong holder) &&
                remoteCraftAuthorityExpiresAt.TryGetValue(uniqueId, out float expiresAt) &&
                Time.realtimeSinceStartup < expiresAt)
                facts.LeaseHolderSteamId = holder;
            else if (locallyOwnedCrafts.Contains(uniqueId)) facts.LeaseHolderSteamId = 0UL;
            facts.CurrentLeaseRevision = stationLeaseRevisions.TryGetValue(uniqueId, out uint revision) ? revision : 0U;
            facts.Cancelled = settlements.TryGetValue(uniqueId, out Settlement settlement) && settlement != null &&
                settlement.State == SettlementState.Settled && settlement.Job != null &&
                settlement.Job.OperationId == request.OperationId;
            return facts;
        }

        private bool SendContainerDeltaFrame(CraftSnapshotContext context, Func<uint, byte[]> encode, byte subtype)
        {
            if (!CraftMessageCodec.EnsureWireFieldCoverage(subtype) || context == null || encode == null ||
                !context.Authorize((Func<bool>)null, outgoing: true) || context.Sequences.NextSequence == uint.MaxValue)
                return false;
            try
            {
                uint sequence = context.Sequences.NextSequence;
                byte[] body = encode(sequence);
                if (body == null) return false;
                var session = context.Session;
                if (!context.IsCurrent() ||
                    !CraftMessageCodec.TryEncode(session.LobbyId, session.HostSteamId, session.Epoch,
                        session.LocalActorSteamId, body, out var envelope) ||
                    !context.Sequences.TryAdvance(sequence)) return false;
                NextSequence = context.Sequences.NextSequence;
                Func<bool> current = () => context.IsCurrent() && context.Sequences.NextSequence == sequence + 1;
                return context.Host
                    ? context.Transport.BroadcastCraftSync(envelope, current)
                    : context.Transport.SendCraftSyncToHost(envelope, current);
            }
            catch (Exception ex)
            {
                if (context.IsCurrent()) WarnCraftSnapshot("Craft container frame deferred: " + ex.Message);
                return false;
            }
        }

        // ── Counts ──────────────────────────────────────────────────────────────────────

        private List<long> SharedContainersOf(long stationUniqueId)
        {
            return CraftContainerDeltaHooks.SharedContainersOf == null
                ? null
                : new List<long>(CraftContainerDeltaHooks.SharedContainersOf(stationUniqueId));
        }

        private static Dictionary<long, CraftContainerSnapshot> CaptureContainerDeltaCounts(IList<long> uids)
        {
            var captured = new Dictionary<long, CraftContainerSnapshot>();
            if (uids == null || CraftContainerDeltaHooks.Capture == null) return captured;
            for (int i = 0; i < uids.Count; i++)
            {
                CraftContainerSnapshot snapshot = CraftContainerDeltaHooks.Capture(uids[i]);
                if (snapshot != null) captured[uids[i]] = snapshot;
            }
            return captured;
        }

        /// <summary>The planner's entries for the containers seen both before and after (a container that vanished plans nothing).</summary>
        private static List<CraftContainerEntry> PlanContainerDelta(IList<long> uids,
            Dictionary<long, CraftContainerSnapshot> before, Dictionary<long, CraftContainerSnapshot> after)
        {
            var containers = new List<CraftContainerCount>();
            if (uids == null || before == null || after == null) return CraftContainerDeltaPlanner.Plan(containers, false);
            for (int i = 0; i < uids.Count; i++)
            {
                long uid = uids[i];
                if (!before.TryGetValue(uid, out CraftContainerSnapshot start) || !after.TryGetValue(uid, out CraftContainerSnapshot end))
                    continue;
                containers.Add(new CraftContainerCount
                {
                    Uid = uid, ObjId = start.ObjId, Shared = true, Before = start.Counts, After = end.Counts,
                });
            }
            return CraftContainerDeltaPlanner.Plan(containers, false);
        }
    }
}
