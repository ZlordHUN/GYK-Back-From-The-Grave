using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        private bool capturingCraftSnapshot, maintainingCraftSnapshot;
        private bool craftCaptureWasEmpty;
        private object craftDirtyToken = new object();

        private void MarkCraftDirtyId(long id)
        {
            dirtyWgoUniqueIds.Add(id);
            unsentHostChanges.Add(id);
            // A second notification for an already dirty station is new intent,
            // even when SetEquals would see no collection change.
            craftDirtyToken = new object();
        }

        // A change the host took from the holder's own state or release, which
        // the holder's game already shows.
        private void MarkCraftDirtyIdFromHolder(long id)
        {
            dirtyWgoUniqueIds.Add(id);
            craftDirtyToken = new object();
        }

        private void RemoveCraftDirtyId(long id)
        {
            dirtyWgoUniqueIds.Remove(id);
            unsentHostChanges.Remove(id);
            craftDirtyToken = new object();
        }

        private sealed class CraftSelectionFact
        {
            internal WorldGameObject Target;
            internal CraftComponent Craft;
            internal CraftPolicy Policy;
            internal bool HasProgress, RawCrafting;
            internal float Progress;
            internal Item ProgressData;
            internal GameRes ProgressParameters;
            internal List<CraftComponent.CraftQueueItem> Queue;
            internal int QueueCount;
            internal CraftNativeCapture Native;

            internal bool IsCurrent(CraftSync receiver, CraftSnapshotTargets targets, CraftPolicy scratch)
            {
                if (!targets.IsCandidateCurrent(Target) || !ReferenceEquals(targets.GetCapturedCraft(Target), Craft) ||
                    !Policy.EqualsPolicy(receiver.FillCraftPolicy(Target.unique_id, scratch))) return false;
                bool hasProgress = CraftNativeCapture.TryReadProgress(Target, out float progress, out Item data, out GameRes parameters);
                if (hasProgress != HasProgress || !ReferenceEquals(data, ProgressData) ||
                    !ReferenceEquals(parameters, ProgressParameters) || (hasProgress && !SameCraftFloat(Progress, progress))) return false;
                if (Craft != null && (Craft.is_crafting != RawCrafting || !ReferenceEquals(Craft.craft_queue, Queue) ||
                    (Craft.craft_queue == null ? 0 : Craft.craft_queue.Count) != QueueCount)) return false;
                return Native == null || Native.IsCurrent();
            }
        }

        private sealed class CraftCaptureProof
        {
            internal CraftSnapshotContext Context;
            internal CraftSnapshotTargets Targets;
            internal ActorOperationSessionBinding Session;
            internal object DirtyToken;
            internal HashSet<long> Dirty;
            internal uint Sequence;
            internal CraftRefreshState RefreshState;
            internal object WorkReleaseToken;
            internal PendingCraftWorkRelease[] WorkReleases;
            internal readonly List<CraftSelectionFact> Facts = new List<CraftSelectionFact>();
            private bool invalid;

            internal bool IsCurrent() => IsCurrent(passiveStep: false);

            /// <summary>
            /// The same proof without re-reading the excluded stations, for a check that follows only this
            /// capture's own reads, encoding or preparation. The host world holds thousands of excluded objects
            /// (every tree and bush), and re-reading all of them at each of these steps made the 2 s craft capture
            /// take 20-270 ms (live 12-06 microstutter). Selected stations, scope, session, dirty work, sequence
            /// and releases are still checked. Nothing is published on this check alone: the check after the
            /// authority query, the one after the session read, the dispatch check and the transport's final
            /// proof are all full.
            /// </summary>
            internal bool IsCurrentAfterPassiveStep() => IsCurrent(passiveStep: true);

            private bool IsCurrent(bool passiveStep)
            {
                if (invalid || !CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return false;
                var receiver = Context.Receiver;
                bool current = Context.IsCurrent() && Targets.IsCurrent() &&
                    (Session == null || (Context.Transport.IsStateReceiverSessionBound(Session) &&
                        Session.LobbyId == Context.LobbyId.m_SteamID && Session.HostSteamId == Context.HostId.m_SteamID &&
                        (Session.Role == ActorOperationSessionRole.Host) == Context.Host)) &&
                    ReferenceEquals(receiver.craftDirtyToken, DirtyToken) && receiver.NextSequence == Sequence &&
                    ReferenceEquals(receiver.craftRefreshState, RefreshState) &&
                    ReferenceEquals(receiver.craftWorkReleaseToken, WorkReleaseToken) &&
                    Context.Sequences.NextSequence == Sequence &&
                    receiver.dirtyWgoUniqueIds.SetEquals(Dirty) &&
                    receiver.ArePreparedCraftWorkReleasesCurrent(WorkReleases);
                // One scratch policy per pass instead of one allocation per station.
                var scratch = new CraftPolicy();
                for (int i = 0; current && i < Facts.Count; i++)
                    if (!passiveStep || Facts[i].Native != null) current = Facts[i].IsCurrent(receiver, Targets, scratch);
                if (!current) invalid = true;
                return current;
            }
        }

        protected override byte[] CaptureSnapshot(out string fingerprint)
        {
            fingerprint = null;
            if (!CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return null;
            if (handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot || maintainingCraftSnapshot || dispatchingCraftSnapshot ||
                isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion ||
                !IsStateReceiverReady || GlobalRemoteApplyActive) return null;
            pendingCraftSnapshot = null;
            craftCaptureWasEmpty = false;
            capturingCraftSnapshot = true;
            try
            {
                if (!TryCaptureCraftSessionContext(CSteamID.Nil, out var context, authenticate: false) ||
                    NextSequence == uint.MaxValue ||
                    !CraftSnapshotTargets.TryCaptureCached(out var targets)) return null;
                var session = context.Session;
                var proof = new CraftCaptureProof
                {
                    Context = context, Targets = targets, Session = session, DirtyToken = craftDirtyToken,
                    Dirty = new HashSet<long>(dirtyWgoUniqueIds), Sequence = NextSequence, RefreshState = craftRefreshState,
                    WorkReleaseToken = craftWorkReleaseToken
                };
                if (!proof.IsCurrent()) return null;
                var entries = new List<CraftStateEntry>();
                foreach (var wgo in targets.CopyCandidates())
                {
                    var craft = targets.GetCapturedCraft(wgo);
                    var fact = new CraftSelectionFact { Target = wgo, Craft = craft, Policy = CaptureCraftPolicy(wgo.unique_id) };
                    fact.HasProgress = CraftNativeCapture.TryReadProgress(wgo, out fact.Progress, out fact.ProgressData, out fact.ProgressParameters);
                    fact.RawCrafting = craft != null && craft.is_crafting;
                    fact.Queue = craft?.craft_queue;
                    fact.QueueCount = fact.Queue == null ? 0 : fact.Queue.Count;
                    proof.Facts.Add(fact);
                    bool dirty = proof.Dirty.Contains(wgo.unique_id);
                    // Never initialize a dormant object just to inspect it. If
                    // selection-relevant work is visible without its component,
                    // defer rather than omitting that unknown selected station.
                    if (craft == null)
                    {
                        if (dirty || (fact.HasProgress && fact.Progress > 0f)) return null;
                        continue;
                    }
                    if (wgo.is_removed || IsDynamicMobCraft(craft)) continue;
                    if (context.Host && fact.Policy.HasOwner) continue;
                    if (!fact.RawCrafting && !(fact.HasProgress && fact.Progress > 0f) && fact.QueueCount == 0 && !dirty) continue;
                    if (!context.Host && !fact.Policy.Preserve) continue;
                    if (!targets.IsTargetCurrent(wgo) || entries.Count >= CraftSnapshotCodec.MaxLiveEntries ||
                        !CraftNativeCapture.TryCapture(wgo, craft, out fact.Native))
                    {
                        WarnCraftSnapshot("Craft capture deferred: a selected native record is unavailable or exceeds its complete bounds.");
                        return null;
                    }
                    CraftStateEntry published = fact.Native.CopyEntry();
                    // Phase B STORY-03 (B-Q3): a running job publishes its operation id, so a player who continues it can name it.
                    published.OperationId = published.IsCrafting ? JobOperationOf(wgo.unique_id, published.CurrentCraftId ?? "") : 0UL;
                    entries.Add(published);
                }
                if (entries.Count == 0)
                {
                    craftCaptureWasEmpty = proof.IsCurrentAfterPassiveStep();
                    return null;
                }
                if (!proof.IsCurrentAfterPassiveStep() ||
                    !CraftSnapshotCodec.TryCreateLive(proof.Sequence, entries, out var snapshot) ||
                    !CraftSnapshotCodec.TryEncode(snapshot, out var body) ||
                    !CraftMessageCodec.TryEncode(session.LobbyId, session.HostSteamId, session.Epoch,
                        session.LocalActorSteamId, body, out var payload)) return null;
                string content = CraftSnapshotCodec.ContentFingerprint(snapshot);
                if (content == null || !proof.IsCurrentAfterPassiveStep()) return null;
                if (!TryPrepareCraftRefreshEnrollment(proof, out var refresh)) return null;
                if (!TryPrepareCraftWorkReleases(proof, out var releases)) return null;
                proof.WorkReleases = releases;
                // Only after native capture is complete may live authority
                // queries run. Observe invalidation after each query, before a
                // later callback can make an obsolete candidate look current.
                if (!proof.IsCurrentAfterPassiveStep() ||
                    !context.Authorize(() => proof.IsCurrentAfterPassiveStep(), outgoing: true) || !proof.IsCurrent()) return null;
                if (!context.Transport.TryGetStateReceiverSession(out var liveSession) || !ReferenceEquals(liveSession, proof.Session) ||
                    !proof.IsCurrent()) return null;
                var dirtyIds = new List<long>();
                foreach (var fact in proof.Facts)
                    if (fact.Native != null && proof.Dirty.Contains(fact.Target.unique_id)) dirtyIds.Add(fact.Target.unique_id);
                // A detached, one-use proof only. Even a valid direct capture or
                // an unchanged candidate must not consume pending work/sequence.
                pendingCraftSnapshot = new CapturedCraftSnapshot(proof, payload, content, dirtyIds.ToArray(), refresh, releases);
                fingerprint = content;
                return payload;
            }
            catch (Exception ex) { WarnCraftSnapshot("Craft capture deferred: " + ex.Message); return null; }
            finally { capturingCraftSnapshot = false; }
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct CraftFloatBits
        {
            [FieldOffset(0)] internal float Value;
            [FieldOffset(0)] internal int Bits;
        }
        private static bool SameCraftFloat(float left, float right) =>
            new CraftFloatBits { Value = left }.Bits == new CraftFloatBits { Value = right }.Bits;
    }
}
