using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {

        protected override void BroadcastPayload(byte[] payload) => DispatchCapturedCraftSnapshot(payload);

        private CraftStateEntry CaptureEntry(WorldGameObject wgo, CraftComponent craft)
        {
            try
            {
                if (!CraftMessageCodec.EnsureWireFieldCoverage(SubCraftFinished) || !Ownership.NativeCraftStateBoundary.EnsureCoverage()) return null;
                var sc = craft.GetSerializedCraftComponent();
                if (!CraftMessageCodec.EnsureWireFieldCoverage(SubCraftFinished) || !Ownership.NativeCraftStateBoundary.TryValidate(sc)) return null;

                var entry = new CraftStateEntry
                {
                    UniqueId = wgo.unique_id,
                    ObjId = wgo.obj_id ?? "",
                    CustomTag = wgo.custom_tag ?? "",
                    PosX = wgo.transform.position.x,
                    PosY = wgo.transform.position.y,
                    PosZ = wgo.transform.position.z,
                    Available = sc.available,
                    IsCrafting = sc.is_crafting,
                    CurrentCraftId = sc.cur_craft_id ?? "",
                    CraftAmount = sc.craft_amount,
                    Progress = wgo.progress,
                    CurItemId = sc.cur_item_id ?? "",
                    CurItemDur = sc.cur_item_dur,
                    DurItemId = sc.dur_item_id ?? "",
                    DurItemDur = sc.dur_item_dur,
                    MultiqualityItemId = sc.multiquality_item_id ?? "",
                    HasMultiqualityResult = sc.multiquality_craft_result != null,
                    MultiqualityResultValueItems = sc.multiquality_craft_result?.value_items ?? 0f,
                    MultiqualityResultValuePerks = sc.multiquality_craft_result?.value_perks ?? 0f,
                    MultiqualityResultValueDifficulty = sc.multiquality_craft_result?.value_difficulty ?? 0f,
                    MultiqualityResultQp1 = sc.multiquality_craft_result?.qp_1 ?? 0f,
                    MultiqualityResultQp2 = sc.multiquality_craft_result?.qp_2 ?? 0f,
                    MultiqualityResultQp3 = sc.multiquality_craft_result?.qp_3 ?? 0f,
                    LastCraftId = sc.last_craft_id ?? "",
                    LastCraftId2 = sc.last_craft_id_2 ?? "",
                    CurLastCraftSlot = sc.cur_last_craft_slot,
                    IsGratitudeSpent = sc.is_gratitude_points_spent_for_craft,
                    IsCurrentCraftGratitude = wgo.is_current_craft_gratitude,
                    WorkerIsPaused = craft.worker_is_paused,
                    // Phase B STORY-03 (B-Q3): a job that runs publishes its operation id, so a player who continues it can name it.
                    OperationId = sc.is_crafting ? JobOperationOf(wgo.unique_id, sc.cur_craft_id ?? "") : 0UL
                };

                if (sc.queue != null && sc.queue.Count > 0)
                {
                    int count = sc.queue.Count;
                    if (count > CraftSnapshotCodec.MaxQueueItems)
                        throw new InvalidOperationException("The entire craft queue exceeds its supported wire bound.");
                    entry.Queue = new List<CraftQueueEntry>(count);
                    for (int i = 0; i < count; i++)
                    {
                        var qi = sc.queue[i];
                        entry.Queue.Add(new CraftQueueEntry
                        {
                            Id = qi.id ?? "",
                            N = qi.n,
                            Infinite = qi.infinite,
                            IsGratitudePointsCraft = qi.is_gratitude_points_craft
                        });
                    }
                }
                else
                {
                    entry.Queue = new List<CraftQueueEntry>(0);
                }

                return entry;
            }
            catch (Exception ex)
            {
                WarnCraftSnapshot($"Error capturing craft entry for {wgo.obj_id}: {ex.Message}");
                return null;
            }
        }

        // Phase D d-craft4r: a body part keeps its parameters through a craft snapshot. Only a running autopsy or insertion
        // job applies (any other item is unchanged). A member installs the host's parameters. The host never takes them from
        // the wire: a native re-install of its own running part keeps the parameters the part held for that same job.
        private sealed class BodyPartHold
        {
            internal List<string> Keys;
            internal List<float> Values;
        }

        private static bool IsRunningBodyPartEntry(CraftStateEntry entry) =>
            entry != null && entry.IsCrafting && !string.IsNullOrEmpty(entry.CurItemId) &&
            CraftBodyPartParameters.IsBodyPartCraftId(entry.CurrentCraftId);

        private bool HoldBodyPartParameters(CraftComponent craft, CraftStateEntry entry, out BodyPartHold hold)
        {
            hold = null;
            if (!IsHost || craft == null || !IsRunningBodyPartEntry(entry)) return true;
            Item part = craft.current_item;
            if (!craft.is_crafting || craft.current_craft == null || craft.current_craft.id != entry.CurrentCraftId ||
                part == null || part.id != entry.CurItemId) return true;
            if (!CraftNativeCapture.TryReadBodyPartParameters(part, out var keys, out var values)) return false;
            hold = new BodyPartHold { Keys = keys, Values = values };
            return true;
        }

        private bool RestoreBodyPartParameters(CraftComponent craft, CraftStateEntry entry, BodyPartHold hold)
        {
            if (craft == null || entry == null || !IsRunningBodyPartEntry(entry)) return true;
            if (!craft.is_crafting || craft.current_craft == null || craft.current_craft.id != entry.CurrentCraftId) return false;
            Item part = craft.current_item;
            if (part == null || part.id != entry.CurItemId) return false;
            if (IsHost)
            {
                if (hold == null) return true;
                return CraftNativeCapture.TryInstallBodyPartParameters(part, hold.Keys, hold.Values);
            }
            var keys = entry.CurItemParamKeys ?? new List<string>(0);
            var values = entry.CurItemParamValues ?? new List<float>(0);
            return CraftNativeCapture.TryInstallBodyPartParameters(part, keys, values);
        }

        private float nextCraftSnapshotWarningAt;

        private void WarnCraftSnapshot(string message)
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextCraftSnapshotWarningAt) return;
            nextCraftSnapshotWarningAt = now + 5f;
            CoopMod.Logger.LogWarning(LogPrefix + " " + message);
        }

        // Diagnostics only: one line per outcome every 10 seconds, so a live
        // log shows whether craft messages arrive and where they stop.
        private readonly Dictionary<string, float> nextCraftReceiveNoteAt = new Dictionary<string, float>(StringComparer.Ordinal);

        private void NoteCraftReceive(string outcome) => NoteCraftLane("Received craft message: " + outcome);

        private void NoteCraftLane(string line)
        {
            float now = Time.realtimeSinceStartup;
            if (nextCraftReceiveNoteAt.TryGetValue(line, out float next) && now < next) return;
            nextCraftReceiveNoteAt[line] = now + 10f;
            CoopMod.Logger.LogInfo(LogPrefix + " " + line);
        }

        private void OnCraftSyncReceived(CSteamID senderID, byte[] payload)
        {
            if (handlingCraftSnapshot || handlingCraftEvent || capturingCraftSnapshot || maintainingCraftSnapshot ||
                isApplyingRemoteCraftState || isApplyingRemoteCraftCompletion) return;
            if (!IsStateReceiverReady || !IsOnline)
            {
                NoteCraftReceive("dropped, this game's craft sync is not ready");
                return;
            }
            if (!CraftMessageCodec.TryDecode(payload, out var message))
            {
                NoteCraftReceive("dropped, the message could not be read");
                return;
            }
            bool snapshotMessage = message.Subtype == SubSnapshot;
            if (!CraftMessageCodec.EnsureWireFieldCoverage(message.Subtype)) return;
            if (snapshotMessage && dispatchingCraftSnapshot) return;
            if (snapshotMessage) handlingCraftSnapshot = true; else handlingCraftEvent = true;
            try
            {
                // Strict grammar precedes authority queries, target lookup and
                // both shared sequence fences. Claimed IDs are not authority.
                if (!TryCaptureCraftSessionContext(senderID, out var context, authenticate: false))
                {
                    NoteCraftReceive("dropped, no bound craft session");
                    return;
                }
                context.Message = message;
                context.RequiresCraftSnapshotRecordCoverage = snapshotMessage || message.Subtype == SubCraftFinished;
                context.RequiresCraftEventRecordCoverage = !snapshotMessage;
                if (!context.Authorize() ||
                    !CraftMessageCodec.EnsureWireFieldCoverage(message.Subtype) || !context.IsCurrent())
                {
                    NoteCraftReceive("dropped, the sender is not authorized for this session (subtype " + message.Subtype + ")");
                    return;
                }
                if (!context.Sequences.CanAccept(senderID.m_SteamID, message.Sequence))
                {
                    NoteCraftReceive("dropped, an old or repeated sequence (subtype " + message.Subtype + ")");
                    return;
                }
                byte[] body = message.CopyPayload();
                if (body == null || !context.IsCurrent()) return;
                if (snapshotMessage)
                {
                    if (!CraftSnapshotCodec.TryDecode(body, out var snapshot))
                    {
                        NoteCraftReceive("dropped, the craft state could not be read");
                        return;
                    }
                    if (!TryPrepareCraftBatch(senderID, snapshot.CopyEntries(), context, out var prepared,
                            setAsideAbsentStations: !context.Host))
                    {
                        WarnCraftSnapshot("Craft state batch deferred: " + (lastCraftBatchRefusal ?? "preparation failed") + ".");
                        return;
                    }
                    int notLoaded = lastCraftBatchNotLoaded, notWoken = lastCraftBatchNotWoken;
                    if (!CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot) ||
                        !context.Sequences.CanAccept(senderID.m_SteamID, snapshot.Sequence) || !prepared.IsCurrent(true)) return;
                    // Consume once immediately before native effects. A native
                    // failure stops later entries but cannot roll back this one.
                    RecordCraftSequence(context, snapshot.Sequence);
                    var outcome = ApplyPreparedCraftBatch(senderID, prepared);
                    NoteCraftReceive("craft state " + outcome + " (" + prepared.Entries.Count + " station(s), " +
                        prepared.Entries.FindAll(row => row.Apply).Count + " taken" +
                        (notLoaded + notWoken > 0
                            ? ", " + notLoaded + " not loaded here and " + notWoken + " not woken here left for later"
                            : "") + ")");
                    return;
                }

                if (CraftContainerDeltaCodec.IsContainerDeltaSubtype(message.Subtype))
                {
                    RecordCraftSequence(context, message.Sequence);
                    HandleContainerDelta(senderID, body, context);
                    return;
                }

                // Reuse native event policy only after the entire immutable
                // envelope and event grammar have passed. No legacy bare body
                // can bypass the session or consume a cursor.
                using (var stream = new MemoryStream(body, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    stream.Position = 6;
                    if (!context.IsCurrent()) return;
                    if (!CraftMessageCodec.EnsureWireFieldCoverage(message.Subtype) || !context.IsCurrent()) return;
                    RecordCraftSequence(context, message.Sequence);
                    if (message.Subtype == SubCraftFinished) HandleCraftFinished(senderID, reader, context);
                    else if (message.Subtype == SubAuthorityClaim) HandleAuthorityClaim(senderID, reader, context);
                    else if (message.Subtype == SubAuthorityRelease) HandleAuthorityRelease(senderID, reader, context);
                    else if (message.Subtype == SubLeaseRequest) HandleLeaseRequest(senderID, reader, context);
                    else if (message.Subtype == SubLeaseDecision) HandleLeaseDecision(senderID, reader, context);
                    else if (message.Subtype == SubSettleRequest) HandleSettleRequest(senderID, reader, context);
                    else if (message.Subtype == SubSettleOrder) HandleSettleOrder(senderID, reader, context);
                    else if (message.Subtype == SubSettleResult) HandleSettleResult(senderID, reader, context);
                    else if (message.Subtype == SubSettleVerdict) HandleSettleVerdict(senderID, reader, context);
                    else if (message.Subtype == SubSettleRestore) HandleSettleRestore(senderID, reader, context);
                    else if (message.Subtype == SubSettleRetire) HandleSettleRetire(senderID, reader, context);
                }
            }
            catch (Exception ex)
            {
                WarnCraftSnapshot("Error processing craft message; native effects may be partial: " + ex.Message);
            }
            finally
            {
                if (snapshotMessage) handlingCraftSnapshot = false; else handlingCraftEvent = false;
            }
        }

        private bool handlingCraftEvent;

    }
}
