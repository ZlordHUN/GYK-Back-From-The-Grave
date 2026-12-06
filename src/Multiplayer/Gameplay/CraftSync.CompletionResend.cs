using System;
using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // A client's completion event that the transport refused. The craft already finished on this
    // game (its outputs exist here, and its campaign bookkeeping ran here), and the host's
    // bookkeeping of it is the only thing the refusal costs. The event carries the lease revision of
    // the grant it was made under, and the host books each (actor, station, revision, recipe) once:
    // a copy it already booked is refused by its replay reservation. So a refused versioned
    // completion may be sent again under a fresh sequence, for as long as the host still honours
    // that grant, without being booked twice. A revision-zero completion that names its operation and
    // iteration has the same key on the host and may be sent again. One that names none has no such key
    // and is never sent again.
    public partial class CraftSync
    {
        private const float CompletionResendIntervalSeconds = 1f;
        // The host admits a completion under a released lease for CompletedLeaseGraceSeconds (30 s);
        // stop well inside it so a late copy is never the one that finds the grant gone.
        private const float CompletionResendWindowSeconds = 20f;
        private const int MaxCompletionResendAttempts = 20;
        private const int MaxCompletionResends = 8;
        private readonly List<CompletionResend> completionResends = new List<CompletionResend>();

        private sealed class CompletionResend
        {
            internal CraftSnapshotContext Context;
            internal string CraftId, ObjId, CustomTag;
            internal uint LeaseRevision;
            internal long UniqueId;
            internal Vector3 Position;
            internal CraftStateEntry FinalState;
            internal float FirstAt, NextAt;
            internal int Attempts;
            // The local attribution id of the native operation, for the log line only.
            internal ulong OperationId;
            // Phase B STORY-03 (B4): the job's operation and the iteration this completion finishes. A resend keeps both.
            internal ulong AuthorityOperationId;
            internal ushort Iteration;
        }

        // The completion event's fields, written by the first send and by every resend alike so
        // the bytes cannot drift apart.
        private static void WriteCompletionFields(BinaryWriter bw, string craftId, uint leaseRevision,
            long uniqueId, string objId, string customTag, Vector3 position, CraftStateEntry finalState,
            ulong operationId, ushort iteration)
        {
            bw.Write(craftId);
            bw.Write(leaseRevision);
            bw.Write(uniqueId);
            bw.Write(objId ?? string.Empty);
            bw.Write(customTag ?? string.Empty);
            bw.Write(position.x);
            bw.Write(position.y);
            bw.Write(position.z);
            bw.Write(operationId);
            bw.Write(iteration);
            bw.Write(finalState != null);
            if (finalState != null)
                WriteEntry(bw, finalState);
        }

        private void QueueCompletionResend(CraftSnapshotContext context, LocalCraftCompletion completion,
            CraftStateEntry finalState, ulong authorityOperationId, ushort iteration)
        {
            if (completion == null || string.IsNullOrEmpty(completion.CraftId) || context == null || !context.IsCurrent()) return;
            // A revision-zero completion is resent only when it names its operation and iteration (the host's key).
            if (completion.LeaseRevision == 0U && (authorityOperationId == 0UL || iteration == 0)) return;
            ulong operationId = 0UL;
            try
            {
                operationId = (completion.NativeScope as NativeCraftCompletionScope)?.Attribution?.Operation?.OperationId ?? 0UL;
            }
            catch (Exception) { }
            // Oldest first out: a newer completion is the one most likely still admissible.
            while (completionResends.Count >= MaxCompletionResends)
            {
                CompletionResend dropped = completionResends[0];
                completionResends.RemoveAt(0);
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Too many refused completions are waiting; the completion of '{dropped.CraftId}' " +
                    $"(uid={dropped.UniqueId}, revision={dropped.LeaseRevision}) will not be sent again.");
            }
            completionResends.Add(new CompletionResend
            {
                Context = context,
                CraftId = completion.CraftId,
                LeaseRevision = completion.LeaseRevision,
                UniqueId = completion.UniqueId,
                ObjId = completion.ObjId,
                CustomTag = completion.CustomTag,
                Position = completion.Position,
                FinalState = finalState,
                FirstAt = Time.realtimeSinceStartup,
                NextAt = Time.realtimeSinceStartup + CompletionResendIntervalSeconds,
                OperationId = operationId,
                AuthorityOperationId = authorityOperationId,
                Iteration = iteration
            });
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} The completion of '{completion.CraftId}' (uid={completion.UniqueId}, revision={completion.LeaseRevision}" +
                (operationId != 0UL ? $", operation {operationId}" : string.Empty) +
                ") was refused by the transport; it will be sent again while the host still honours the grant.");
        }

        // Called every frame from this component's update. It sends outside every other craft
        // window, one attempt a second per completion, and forgets a completion that was sent,
        // outlived its window, ran out of attempts or belongs to a session that is gone.
        private void RunCompletionResends()
        {
            if (completionResends.Count == 0) return;
            if (!IsStateReceiverReady || handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot ||
                maintainingCraftSnapshot || dispatchingCraftSnapshot || flushingCraftWorkReleases ||
                isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion || GlobalRemoteApplyActive)
                return;
            float now = Time.realtimeSinceStartup;
            // A sent completion may call out; walk a copy so the list can change under the loop.
            foreach (CompletionResend resend in completionResends.ToArray())
            {
                if (!completionResends.Contains(resend)) continue;
                if (resend.Context == null || !resend.Context.IsCurrent() ||
                    now - resend.FirstAt > CompletionResendWindowSeconds || resend.Attempts >= MaxCompletionResendAttempts)
                {
                    completionResends.Remove(resend);
                    if (resend.Context != null && resend.Context.IsCurrent())
                        CoopMod.Logger.LogWarning(
                            $"{LogPrefix} The completion of '{resend.CraftId}' (uid={resend.UniqueId}, " +
                            $"revision={resend.LeaseRevision}) could not be sent within its window; the host will not book it.");
                    continue;
                }
                if (now < resend.NextAt) continue;
                resend.Attempts++;
                resend.NextAt = now + CompletionResendIntervalSeconds;
                bool sent = false;
                try
                {
                    CompletionResend current = resend;
                    sent = SendCraftEvent(current.Context, SubCraftFinished,
                        bw => WriteCompletionFields(bw, current.CraftId, current.LeaseRevision, current.UniqueId,
                            current.ObjId, current.CustomTag, current.Position, current.FinalState,
                            current.AuthorityOperationId, current.Iteration),
                        () => current.Context.IsCurrent());
                }
                catch (Exception ex)
                {
                    if (resend.Context.IsCurrent()) WarnCraftSnapshot("Craft completion resend deferred: " + ex.Message);
                }
                if (!sent) continue;
                completionResends.Remove(resend);
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Sent client craft completion again: {resend.CraftId}, uid={resend.UniqueId}, " +
                    $"revision={resend.LeaseRevision}, attempt {resend.Attempts}" +
                    (resend.OperationId != 0UL ? $", operation {resend.OperationId}" : string.Empty));
            }
        }
    }
}
