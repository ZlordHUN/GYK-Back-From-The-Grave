using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Phase A WP-6 stage 2, sub-slice (ii): the reads of the personal inventory lane that the start claim's judgement
    // needs. Both are read-only. The member reads its acknowledged revision; the host reads the copy it confirmed.
    public partial class InventorySync
    {
        // Member side: the acknowledged revision, only while the personal inventory is clean and nothing is in flight.
        internal bool TryReadPersonalCheckpointPrefix(out uint revision)
        {
            revision = 0U;
            if (personalInventoryActor == null || lastAcknowledgedPersonalInventoryRevision == 0U ||
                personalInventoryCheckpointDirty || personalInventoryCheckpointInFlightRevision != 0U) return false;
            revision = lastAcknowledgedPersonalInventoryRevision;
            return true;
        }

        // Member side, at send time: the acknowledged revision is still the one the start was prefixed with.
        internal bool IsPersonalCheckpointAcknowledged(uint revision) =>
            revision != 0U && lastAcknowledgedPersonalInventoryRevision == revision;

        private sealed class ConfirmedRootPin
        {
            internal Item Item;
            internal byte[] Digest;
        }

        // Host side: the copy the host confirmed for one member, with every item node of that copy. The shell is only a
        // carrier for the two root lists, so each carried root gets its own four-edge semantic digest. Counting the shell
        // as an item would wrongly make an otherwise-valid depth-four root exceed the profile tree bound.
        internal bool TryReadConfirmedPersonalCopy(ulong actorSteamId,
            ActorOperationSessionBinding expectedSession, Func<bool> eventIsCurrent,
            out CraftPayerConfirmedCopy copy)
        {
            copy = null;
            RemotePersonalInventoryCheckpoint checkpoint;
            if (!remotePersonalInventoryCheckpoints.TryGetValue(actorSteamId, out checkpoint) ||
                checkpoint == null || checkpoint.Inventory == null || checkpoint.Revision == 0U ||
                checkpoint.Actor == null || checkpoint.Actor.SteamId != actorSteamId ||
                eventIsCurrent == null || !eventIsCurrent() || expectedSession == null ||
                expectedSession.Role != ActorOperationSessionRole.Host ||
                expectedSession.LocalActorSteamId == 0UL ||
                expectedSession.LocalActorSteamId != expectedSession.HostSteamId ||
                actorSteamId == expectedSession.LocalActorSteamId) return false;

            // The checkpoint's item image is detached state, but it remains mutable native objects. Capture the exact
            // actor/session/revision/shell and semantic pins for every carried root before canonical writers run. The
            // proof is retained by the copy and is also passed into each serializer/materializer callback.
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null ||
                !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding liveSession) ||
                !ReferenceEquals(liveSession, expectedSession) ||
                !transport.IsStateReceiverSessionBound(expectedSession) ||
                !eventIsCurrent()) return false;
            CharacterHandleContinuation actor = checkpoint.Actor;
            if (!SteamIdCharacterResolver.TryResume(actor,
                    out SteamIdCharacterHandle actorHandle, out _) ||
                actorHandle == null || actorHandle.SteamId != actorSteamId) return false;
            uint revision = checkpoint.Revision;
            Item inventory = checkpoint.Inventory;
            List<Item> primary = inventory.inventory;
            List<Item> secondary = inventory.secondary_inventory;
            Item[] primaryRows = primary == null ? null : primary.ToArray();
            Item[] secondaryItemRows = secondary == null ? null : secondary.ToArray();
            string inventoryJson = checkpoint.InventoryJson;
            List<string> secondaryJson = checkpoint.SecondaryJson;
            string[] secondaryRows = secondaryJson == null ? null : secondaryJson.ToArray();
            if (!TryCaptureRootPins(primaryRows, secondaryItemRows,
                    out ConfirmedRootPin[] rootPins)) return false;

            // This lightweight fence is called around every native writer used by the bounded census. It checks the
            // actor, session, checkpoint, and exact shell/list topology without rehashing every tree on each node.
            // A full semantic digest is checked at the capture boundary below and again after the complete census.
            bool IsQuicklyCurrent()
            {
                try
                {
                    if (!eventIsCurrent() || !ReferenceEquals(InventorySync.Instance, this) ||
                        !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                        !transport.IsStateReceiverSessionBound(expectedSession) ||
                        !SteamIdCharacterResolver.TryResume(actor,
                            out SteamIdCharacterHandle currentActor, out _) ||
                        !ReferenceEquals(currentActor, actorHandle) ||
                        currentActor.SteamId != actorSteamId ||
                        !remotePersonalInventoryCheckpoints.TryGetValue(actorSteamId,
                            out RemotePersonalInventoryCheckpoint current) ||
                        !ReferenceEquals(current, checkpoint) ||
                        !ReferenceEquals(checkpoint.Actor, actor) ||
                        checkpoint.Revision != revision ||
                        !ReferenceEquals(checkpoint.Inventory, inventory) ||
                        !ReferenceEquals(inventory.inventory, primary) ||
                        !ReferenceEquals(inventory.secondary_inventory, secondary) ||
                        !SameItemRows(primary, primaryRows) ||
                        !SameItemRows(secondary, secondaryItemRows) ||
                        !string.Equals(checkpoint.InventoryJson, inventoryJson,
                            StringComparison.Ordinal) ||
                        !ReferenceEquals(checkpoint.SecondaryJson, secondaryJson) ||
                        !SameStringRows(secondaryJson, secondaryRows)) return false;

                    return eventIsCurrent() &&
                        transport.IsStateReceiverSessionBound(expectedSession);
                }
                catch (Exception) { return false; }
            }

            bool IsStillCurrent()
            {
                if (!IsQuicklyCurrent()) return false;
                for (int i = 0; i < rootPins.Length; i++)
                {
                    ConfirmedRootPin pin = rootPins[i];
                    if (pin == null || pin.Item == null || pin.Digest == null ||
                        !ItemContentDigest.TryCompute(pin.Item, out byte[] currentDigest,
                            out _) || !SameBytes(pin.Digest, currentDigest)) return false;
                }
                return IsQuicklyCurrent();
            }

            if (!IsStillCurrent()) return false;

            var nodes = new List<CraftPayerDocument>();
            if (!CraftPayerCustodyRuntime.TryCollectNodes(inventory, nodes,
                    IsQuicklyCurrent) || !IsStillCurrent())
                return false;

            copy = new CraftPayerConfirmedCopy(revision, nodes,
                IsQuicklyCurrent, IsStillCurrent);
            return true;
        }

        private static bool TryCaptureRootPins(Item[] primaryRows, Item[] secondaryRows,
            out ConfirmedRootPin[] pins)
        {
            pins = null;
            int primaryCount = primaryRows == null ? 0 : primaryRows.Length;
            int secondaryCount = secondaryRows == null ? 0 : secondaryRows.Length;
            if (primaryCount > CraftPayerNodeCollector.MaximumSlots ||
                secondaryCount > CraftPayerNodeCollector.MaximumSlots ||
                primaryCount > CraftPayerNodeCollector.MaximumNodes - secondaryCount)
                return false;
            var result = new List<ConfirmedRootPin>(primaryCount + secondaryCount);
            if (primaryRows != null)
            {
                for (int i = 0; i < primaryRows.Length; i++)
                {
                    Item item = primaryRows[i];
                    // A null primary slot is malformed. Empty secondary slots have a separate, explicit allowance.
                    if (item == null || !TryCaptureRootPin(item, result)) return false;
                }
            }
            if (secondaryRows != null)
            {
                for (int i = 0; i < secondaryRows.Length; i++)
                {
                    Item item = secondaryRows[i];
                    if (item == null) continue;
                    if (!TryCaptureRootPin(item, result)) return false;
                }
            }
            pins = result.ToArray();
            return true;
        }

        private static bool TryCaptureRootPin(Item item, List<ConfirmedRootPin> pins)
        {
            if (item == null || pins == null ||
                !ItemContentDigest.TryCompute(item, out byte[] digest, out _) ||
                digest == null || digest.Length == 0) return false;
            pins.Add(new ConfirmedRootPin { Item = item, Digest = (byte[])digest.Clone() });
            return true;
        }

        private static bool SameItemRows(List<Item> current, Item[] expected)
        {
            if (expected == null) return current == null;
            if (current == null || current.Count != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (!ReferenceEquals(current[i], expected[i])) return false;
            return true;
        }

        private static bool SameStringRows(List<string> current, string[] expected)
        {
            if (expected == null) return current == null;
            if (current == null || current.Count != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (!string.Equals(current[i], expected[i], StringComparison.Ordinal)) return false;
            return true;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }
    }
}
