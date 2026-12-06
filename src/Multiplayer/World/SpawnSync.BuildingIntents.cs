using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Decision 75: a member asks the host before the builder pays. The flow is
    //   1. the member's press sends an intent (sub-type 17) and holds the native placement;
    //   2. the host runs the ordered checks and reserves the footprint (approve, sub-type 18)
    //      or refuses through the existing terminal answer (sub-type 6), reserving nothing;
    //   3. on approval the builder's own game takes the cost and creates the placement, which
    //      goes out as the existing placement request (sub-type 5) under the intent's id;
    //      a builder who cannot pay sends a decline (sub-type 19) and the host releases the spot;
    //   4. the host creates the building from its reservation and answers with the canonical
    //      placement (sub-type 6 or 5 per the existing lane); a terminal refusal refunds the
    //      builder once, and an acknowledgement settles the record.
    public partial class SpawnSync
    {
        private const byte SubBuildingIntentRequest = 17;
        private const byte SubBuildingIntentDecision = 18;
        private const byte SubBuildingIntentDeclined = 19;

        private sealed class PendingBuildingIntent
        {
            public long OpId;
            public string ObjId;
            public string ZoneId;
            public Vector3 Position;
            public int Variation;
            public List<Vector2> Cells;
            public float DeadlineAt;
            public bool Approved;
            public List<KeyValuePair<string, int>> Needs;
            public List<ZoneTakeEntry> ZoneTake;
        }

        private readonly SpawnSyncBuildingIntentLedger buildingIntents = new SpawnSyncBuildingIntentLedger();
        private readonly SpawnSyncBuildingPayments buildingPayments = new SpawnSyncBuildingPayments();
        // EG: the zone containers this builder took from, held out of its own snapshots until the host answers.
        private readonly ZoneTakeHoldTable zoneTakeHolds = new ZoneTakeHoldTable(SharedContainerHoldRegistry.Production);
        private PendingBuildingIntent pendingBuildingIntent;

        // Phase D d-save1b2: the host's placement receipts (reserved, placed, refused, released). The glue binds them.
        // An unbound hook refuses the reservation (fail closed).
        private static Func<ulong, ulong, bool> placementReservedReceipt;
        private static Func<ulong, ulong, string, bool> placementPlacedReceipt;
        private static Func<ulong, ulong, ushort, bool> placementRefusedReceipt;
        private static Func<ulong, ulong, bool> placementReleasedReceipt;

        // The refusal code a placement carries when the host has no reservation for it.
        private const ushort PlacementCodeNoReservation = 8;

        // The refusal code of a placement the host could not create.
        private const ushort PlacementCodeNotCreated = 9;

        // The refusal code of a placement whose builder's zone take the host could not check or remove (EE).
        private const ushort PlacementCodeZoneTakeRefused = 10;

        internal static void BindBuildingPlacementReceipts(Func<ulong, ulong, bool> reserved,
            Func<ulong, ulong, string, bool> placed, Func<ulong, ulong, ushort, bool> refused,
            Func<ulong, ulong, bool> released)
        {
            placementReservedReceipt = reserved;
            placementPlacedReceipt = placed;
            placementRefusedReceipt = refused;
            placementReleasedReceipt = released;
        }

        private static bool RecordBuildingReservation(ulong sender, long opId) =>
            placementReservedReceipt != null && placementReservedReceipt(sender, unchecked((ulong)opId));

        private static bool RecordBuildingPlaced(ulong sender, long opId, string objectId) =>
            placementPlacedReceipt != null && placementPlacedReceipt(sender, unchecked((ulong)opId), objectId);

        private static bool RecordBuildingRefused(ulong sender, long opId, ushort code) =>
            placementRefusedReceipt != null && placementRefusedReceipt(sender, unchecked((ulong)opId), code);

        // Records every unplaced reservation released since the last take. A release is unpaid, so nothing refunds.
        private void RecordReleasedBuildingReservations()
        {
            var released = new List<KeyValuePair<ulong, long>>();
            buildingIntents.TakeReleasedUnplaced(released);
            foreach (KeyValuePair<ulong, long> entry in released)
            {
                if (placementReleasedReceipt == null ||
                    !placementReleasedReceipt(entry.Key, unchecked((ulong)entry.Value)))
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} A released building reservation could not be recorded: temp_uid={entry.Value}");
            }
        }

        internal static bool TryPrepareLocalBuildingSaveAsk(out string refusal)
        {
            refusal = null;
            SpawnSync sync = Instance;
            return sync == null || sync.TryPrepareBuildingSaveAsk(out refusal);
        }

        /// <summary>
        /// A member whose building waits for the host, or whose paid placement has no answer
        /// yet, gives no save body: the cost is held only in memory until that answer (decision 29).
        /// </summary>
        private bool TryPrepareBuildingSaveAsk(out string refusal)
        {
            refusal = null;
            if (pendingBuildingIntent == null && !buildingPayments.HasUnresolved()) return true;
            refusal = "a building waits for the host's answer";
            return false;
        }

        /// <summary>
        /// The member's press. Returns true when the native placement must not run now: the
        /// intent was sent, or a placement is already waiting. Returns false for a host, an
        /// offline session, or any state where the native path has no sync to ask.
        /// </summary>
        internal bool TryHoldBuildingPlacementForIntent()
        {
            if (!IsSyncEnabled || !IsOnline || IsHost) return false;
            if (pendingBuildingIntent != null)
            {
                NoteBuildingIntent("A building is already waiting for the host.");
                return true;
            }
            if (inFlightBuildingPlacementId != 0L || pendingBuildingPlacements.Count > 0)
            {
                NoteBuildingIntent("Building placement is waiting for the host. Try again when earlier placements are confirmed.");
                return true;
            }
            if (!buildingPayments.HasRoomForPayment())
            {
                NoteBuildingIntent("Too many building costs await the host. Try again shortly.");
                return true;
            }

            WorldGameObject candidate = FloatingWorldGameObject.cur_floating?.wobj;
            if (candidate == null || string.IsNullOrEmpty(candidate.obj_id) || candidate.obj_id == "0")
                return true;
            Vector3 position = FloatingWorldGameObject.cur_floating_pos;
            string zoneId = ResolvePlacementZoneId(position);
            List<Vector2> cells = CaptureLocalPreviewFootprint(candidate);
            if (string.IsNullOrEmpty(zoneId) || cells.Count == 0 ||
                cells.Count > BuildingIntentRules.MaxFootprintCells)
            {
                NoteBuildingIntent("This spot cannot be checked by the host. Nothing was taken.");
                return true;
            }
            long opId = AllocateTemporaryPlacementId();
            if (opId == 0L)
            {
                NoteBuildingIntent("The placement could not get a request id. Nothing was taken.");
                return true;
            }

            var intent = new PendingBuildingIntent
            {
                OpId = opId,
                ObjId = candidate.obj_id,
                ZoneId = zoneId,
                Position = position,
                Variation = candidate.variation,
                Cells = cells,
                DeadlineAt = Time.realtimeSinceStartup + BuildingIntentRules.MemberWaitSeconds
            };
            pendingBuildingIntent = intent;
            if (!SendBuildingIntentRequest(intent))
            {
                pendingBuildingIntent = null;
                NoteBuildingIntent("The placement could not be sent. Nothing was taken.");
            }
            return true;
        }

        private void HandleBuildingIntentRequest(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            object operation = CaptureSyncSequenceOperation();
            if (operation == null) return;
            Func<string> admitted = CaptureSenderSessionGuard(senderID, false, operation);

            long opId = reader.ReadInt64();
            string objId = BoundedBinaryReads.ReadString(reader);
            string zoneId = BoundedBinaryReads.ReadString(reader);
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();
            float z = reader.ReadSingle();
            int variation = reader.ReadInt32();
            int cellCount = reader.ReadInt32();
            if (!IsTemporaryPlacementId(opId) || string.IsNullOrEmpty(objId) || objId == "0" ||
                HasOversizeIdentifier(senderID, "building intent", objId, zoneId) ||
                cellCount <= 0 || cellCount > BuildingIntentRules.MaxFootprintCells ||
                !IsFiniteSpot(x, y, z))
            {
                return;
            }
            var cells = new List<long>(cellCount);
            for (int i = 0; i < cellCount; i++)
            {
                int cellX = reader.ReadInt32();
                int cellY = reader.ReadInt32();
                cells.Add(BuildingIntentRules.CellKey(cellX, cellY));
            }

            ulong sender = senderID.m_SteamID;
            RecordReleasedBuildingReservations();
            double now = Time.realtimeSinceStartup;
            bool admittedNow = admitted() == null;
            bool zoneMatches = !string.IsNullOrEmpty(zoneId) &&
                               zoneId == ResolvePlacementZoneId(new Vector3(x, y, z));
            BuildingIntentRefusal verdict = buildingIntents.Reserve(
                sender, opId, objId, x, y, z, cells, now, IsCanonicalBuildingAlive,
                admittedNow, IsPlaceableBuildingRecipe(objId), zoneMatches);
            if (verdict == BuildingIntentRefusal.Duplicate && buildingIntents.IsReserved(sender, opId, now))
                verdict = BuildingIntentRefusal.None;
            if (verdict != BuildingIntentRefusal.None)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Refused building intent from {senderID}: temp_uid={opId}, obj_id={objId}, " +
                    $"reason={verdict}, variation={variation}");
                SendTerminalBuildingPlacement(sender, opId, operation);
                return;
            }
            // The reservation is recorded before the host answers. A refused record answers nothing it has not kept.
            if (!RecordBuildingReservation(sender, opId))
            {
                buildingIntents.Release(sender, opId);
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused building intent from {senderID}: temp_uid={opId}, the reservation could not be recorded");
                SendTerminalBuildingPlacement(sender, opId, operation);
                return;
            }
            SendBuildingIntentDecision(sender, opId, operation);
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Approved building intent from {senderID}: temp_uid={opId}, obj_id={objId}, cells={cells.Count}");
        }

        private void HandleBuildingIntentDecision(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            ulong origin = reader.ReadUInt64();
            long opId = reader.ReadInt64();
            bool approved = reader.ReadBoolean();
            if (origin != SteamUser.GetSteamID().m_SteamID) return;

            PendingBuildingIntent intent = pendingBuildingIntent;
            if (intent == null || intent.Approved || intent.OpId != opId) return;
            if (!approved)
            {
                pendingBuildingIntent = null;
                NoteBuildingIntent("The host did not approve this placement. Nothing was taken.");
                return;
            }

            intent.Approved = true;
            PayApprovedBuildingIntent(intent);
            if (ReferenceEquals(pendingBuildingIntent, intent))
            {
                // The native placement did not commit, so nothing was placed. Refund only what it took.
                pendingBuildingIntent = null;
                if (intent.Needs != null && SpawnSyncBuildingIntentNative.PlacementStarted)
                    ReturnBuildingCost(intent.OpId, intent.Needs, "the placement did not start");
                SendBuildingIntentDeclined(intent.OpId);
                NoteBuildingIntent("This placement could not be paid. Nothing was taken.");
            }
        }

        private void HandleBuildingIntentDeclined(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            long opId = reader.ReadInt64();
            if (!IsTemporaryPlacementId(opId)) return;
            buildingIntents.Release(senderID.m_SteamID, opId);
        }

        private void PayApprovedBuildingIntent(PendingBuildingIntent intent)
        {
            if (!SpawnSyncBuildingIntentNative.TryReadPayable(intent.ObjId, intent.Position, out List<KeyValuePair<string, int>> needs))
                return;
            // EE: when the sources cannot be split exactly, the approved placement keeps today's flow
            // (the whole cost is recorded and the zone part is not sent). It is logged, never declined.
            if (!SpawnSyncBuildingIntentNative.BeginTakeCapture(out string reason))
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} The zone take is not split for temp_uid={intent.OpId} ({reason}); " +
                    "the placement keeps today's flow.");
                intent.Needs = needs;
                try
                {
                    SpawnSyncBuildingIntentNative.PlaceApproved();
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogError($"{LogPrefix} The approved placement failed: {ex.Message}");
                }
                return;
            }
            // A placeholder keeps the commit gate open; the commit records the split by source.
            intent.Needs = new List<KeyValuePair<string, int>>();
            try
            {
                SpawnSyncBuildingIntentNative.PlaceApproved();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"{LogPrefix} The approved placement failed: {ex.Message}");
            }
            finally
            {
                if (SpawnSyncBuildingIntentNative.TakeCaptureActive)
                {
                    SpawnSyncBuildingIntentNative.EndTakeCapture(out var personal, out var zone);
                    intent.Needs = personal;
                    intent.ZoneTake = zone;
                }
            }
        }

        /// <summary>
        /// Called by the native commit: the placement request under the intent's id is about to
        /// be sent, and the cost it took is recorded until the host answers.
        /// </summary>
        private long ApprovedBuildingIntentOpId(WorldGameObject wgo)
        {
            PendingBuildingIntent intent = pendingBuildingIntent;
            if (intent == null || !intent.Approved || intent.Needs == null || wgo == null ||
                !BuildingIntentRules.IsCommittedForm(intent.ObjId, wgo.obj_id))
                return 0L;
            return intent.OpId;
        }

        private void CommitApprovedBuildingIntent(long opId)
        {
            PendingBuildingIntent intent = pendingBuildingIntent;
            if (intent == null || intent.OpId != opId) return;
            // The removal has run by the commit, so the split is read here (EE).
            if (SpawnSyncBuildingIntentNative.TakeCaptureActive)
            {
                SpawnSyncBuildingIntentNative.EndTakeCapture(out var personal, out var zone);
                intent.Needs = personal;
                intent.ZoneTake = zone;
            }
            if (!buildingPayments.RecordPaid(opId, intent.Needs))
                CoopMod.Logger.LogError($"{LogPrefix} Could not record the paid cost for temp_uid={opId}");
            if (pendingBuildingPlacements.TryGetValue(opId, out PendingBuildingPlacement pending) && pending != null)
                pending.ZoneTake = intent.ZoneTake ?? new List<ZoneTakeEntry>();
            // EG: the hold starts at the native take (this commit) and lasts until the host's answer.
            if (intent.ZoneTake != null && intent.ZoneTake.Count > 0 &&
                !zoneTakeHolds.Hold(opId, intent.ZoneTake, Time.realtimeSinceStartup))
                CoopMod.Logger.LogError($"{LogPrefix} Could not hold the zone containers of temp_uid={opId}");
            pendingBuildingIntent = null;
        }

        /// <summary>The host's terminal refusal for an intent that was never approved: nothing was taken.</summary>
        private bool RefuseBuildingIntent(long opId)
        {
            PendingBuildingIntent intent = pendingBuildingIntent;
            if (intent == null || intent.Approved || intent.OpId != opId) return false;
            pendingBuildingIntent = null;
            NoteBuildingIntent("The host refused this placement. Nothing was taken.");
            return true;
        }

        private void ExpireBuildingIntent(float now)
        {
            PendingBuildingIntent intent = pendingBuildingIntent;
            if (intent == null || intent.Approved || now < intent.DeadlineAt) return;
            pendingBuildingIntent = null;
            NoteBuildingIntent("The host did not answer the placement in time. Nothing was taken.");
        }

        /// <summary>
        /// The host's refusal for a placement that was paid: the builder refunds the record once.
        /// The record is settled, so a late acknowledgement changes nothing.
        /// </summary>
        private void RefundPaidBuildingCost(long opId)
        {
            // EG: a refused placement hands back the exact zone part to the containers it came from, then the
            // personal part is refunded. Nothing is restored for a placement that was never held.
            RestoreHeldZoneTake(opId);
            if (buildingPayments.TryRefund(opId, out List<KeyValuePair<string, int>> items))
                ReturnBuildingCost(opId, items, "the host refused the placement");
        }

        private void AcknowledgePaidBuildingCost(long opId) => buildingPayments.Acknowledge(opId);

        // EG: the local copies of the containers take the exact removed entries back. Every entry is re-added
        // once, to the same container, by item id and count (a quality id keeps its quality).
        private void RestoreHeldZoneTake(long opId)
        {
            // The hold ends here and only here, on the host's refusal; a placement that was never held restores nothing.
            if (!zoneTakeHolds.Refuse(opId, out List<ZoneTakeEntry> entries)) return;
            foreach (ZoneTakeEntry entry in entries)
            {
                WorldGameObject chest = WorldMap.GetWorldGameObjectByUniqueId(entry.ContainerUniqueId, false);
                if (chest?.data == null || !chest.data.AddItem(entry.ItemId, entry.Count))
                    CoopMod.Logger.LogError(
                        $"{LogPrefix} The zone part of temp_uid={opId} could not be put back in container " +
                        $"uid={entry.ContainerUniqueId}: item={entry.ItemId} count={entry.Count}");
            }
            CoopMod.Logger.LogInfo($"{LogPrefix} Put back the zone part of temp_uid={opId}: {entries.Count} entries");
        }

        // EG: a zone container held for a placement is skipped by this builder's own snapshots.
        internal bool IsZoneTakeHeld(long containerUniqueId) => zoneTakeHolds.IsHeld(containerUniqueId);

        private void ClearZoneTakeHolds() => zoneTakeHolds.Clear();

        private void ExpireZoneTakeHolds(float now)
        {
            var released = new List<long>();
            if (zoneTakeHolds.Expire(now, released) == 0) return;
            foreach (long id in released)
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} No answer for temp_uid={id} within the bound; its zone containers are released without restoring.");
        }

        private void ReturnBuildingCost(long opId, List<KeyValuePair<string, int>> items, string reason)
        {
            if (SpawnSyncBuildingIntentNative.TryReturnItems(items))
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Returned the building cost of temp_uid={opId}: {reason}");
                return;
            }
            CoopMod.Logger.LogError(
                $"{LogPrefix} The building cost of temp_uid={opId} could not be returned ({reason}); check the inventory");
        }

        // Host: the reserved footprint is released only through the ledger's own rules
        // (a decline, an expiry, a failed create, or a peer who leaves).
        private static bool IsCanonicalBuildingAlive(long uniqueId)
        {
            WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
            return wgo != null && !wgo.is_removed;
        }

        private static bool IsPlaceableBuildingRecipe(string objId)
        {
            if (string.IsNullOrEmpty(objId) || objId == "0") return false;
            ObjectDefinition definition = GameBalance.me?.GetDataOrNull<ObjectDefinition>(objId);
            if (definition == null) return false;
            try { return !definition.IsNPC(); }
            catch { return false; }
        }

        private static string ResolvePlacementZoneId(Vector3 position)
        {
            return WorldZone.GetZoneOfPoint(position)?.id ?? string.Empty;
        }

        private static bool IsFiniteSpot(float x, float y, float z)
        {
            return !float.IsNaN(x) && !float.IsInfinity(x) &&
                   !float.IsNaN(y) && !float.IsInfinity(y) &&
                   !float.IsNaN(z) && !float.IsInfinity(z);
        }

        private bool SendBuildingIntentRequest(PendingBuildingIntent intent)
        {
            object operation = CaptureSyncSequenceOperation();
            if (operation == null || !TryReserveNextSequence(operation, out uint sequence)) return false;
            using (var stream = new MemoryStream(256))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubBuildingIntentRequest);
                writer.Write(sequence);
                writer.Write(intent.OpId);
                writer.Write(intent.ObjId);
                writer.Write(intent.ZoneId);
                writer.Write(intent.Position.x);
                writer.Write(intent.Position.y);
                writer.Write(intent.Position.z);
                writer.Write(intent.Variation);
                writer.Write(intent.Cells.Count);
                foreach (Vector2 cell in intent.Cells)
                {
                    writer.Write(Mathf.RoundToInt(cell.x));
                    writer.Write(Mathf.RoundToInt(cell.y));
                }
                writer.Flush();
                SteamP2PManager.Instance?.SendSpawnSyncToHost(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(operation));
            }
            CoopMod.Logger.LogInfo($"{LogPrefix} Requested building intent: temp_uid={intent.OpId}, obj_id={intent.ObjId}");
            return true;
        }

        private void SendBuildingIntentDecision(ulong originSteamId, long opId, object operation)
        {
            if (originSteamId == 0UL || !IsTemporaryPlacementId(opId) ||
                operation == null || !IsSyncSequenceOperationCurrent(operation) ||
                !TryReserveNextSequence(operation, out uint sequence)) return;
            using (var stream = new MemoryStream(32))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubBuildingIntentDecision);
                writer.Write(sequence);
                writer.Write(originSteamId);
                writer.Write(opId);
                writer.Write(true);
                writer.Flush();
                SteamP2PManager.Instance?.BroadcastSpawnSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(operation));
            }
        }

        private void SendBuildingIntentDeclined(long opId)
        {
            object operation = CaptureSyncSequenceOperation();
            if (operation == null || !IsTemporaryPlacementId(opId) ||
                !TryReserveNextSequence(operation, out uint sequence)) return;
            using (var stream = new MemoryStream(24))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubBuildingIntentDeclined);
                writer.Write(sequence);
                writer.Write(opId);
                writer.Flush();
                SteamP2PManager.Instance?.SendSpawnSyncToHost(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(operation));
            }
        }

        private void NoteBuildingIntent(string line)
        {
            try
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + line);
            }
            catch (Exception) { }
        }
    }
}
