using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Native-free, byte-compatible grammar for InventorySync v3 operations.
    /// Embedded Item JSON remains opaque here; receive callers must authenticate
    /// direction and validate each installable tree before native materialization.
    /// </summary>
    internal static class InventoryOperationV3Codec
    {
        internal const byte Version = 3;
        internal const byte ChestMoveRequestSubtype = 1;
        internal const byte ChestMoveResultSubtype = 2;
        internal const byte PersonalUseRequestSubtype = 3;
        internal const byte PersonalUseDecisionSubtype = 4;
        internal const byte PersonalInventoryCheckpointSubtype = 5;
        internal const byte PersonalInventoryCheckpointAckSubtype = 6;
        internal const byte ChestMoveResultAckSubtype = 7;
        // Floor chest frames (decision 108, slice d-floor4 part a). Each new subtype is its own frame step: the
        // existing frames keep their layout. Forward goes host to holder, Answer goes holder to host, and the
        // contents relay goes holder to host and then from host to the floor's occupants.
        internal const byte FloorChestMoveRequestSubtype = 8;
        internal const byte FloorChestMoveForwardSubtype = 9;
        internal const byte FloorChestMoveAnswerSubtype = 10;
        internal const byte FloorChestContentsRelaySubtype = 11;
        // Revision 68: nested personal-tree deposits carry a source witness.
        // Revision 69: subtype 5 appends bounded bag-acquisition witnesses and
        // subtype 6 appends their host confirmations. Other records retain bytes.
        internal const byte NestedChestDepositRequestSubtype = 12;
        internal const int MaxFrameBytes = 1024 * 1024;
        internal const int MaxSecondaryItems = 256;
        internal const int MaxFloorChestItems = 256;
        internal const int MaxFloorChestReasonBytes = 512;
        internal const int MaxNestedChestDepositPathDepth = 4;
        internal const ushort MaxNestedChestDepositPathIndex = 4095;
        internal const byte NestedChestDepositCheckpointSource = 0;
        internal const byte NestedChestDepositWithdrawalReceiptSource = 1;
        internal const int MaxPersonalBagAcquisitionWitnesses = 16;
        internal const int MaxPersonalBagAcquisitionDropIdBytes = 128;

        private static readonly Type[] CoverageTypes =
        {
            typeof(ChestMoveRequest),
            typeof(ChestMoveResult),
            typeof(PersonalUseRequest),
            typeof(PersonalUseDecision),
            typeof(PersonalInventoryCheckpoint),
            typeof(PersonalBagAcquisitionWitness),
            typeof(PersonalInventoryCheckpointAck),
            typeof(ChestMoveResultAck),
            typeof(FloorChestMoveRequest),
            typeof(FloorChestMoveForward),
            typeof(FloorChestMoveAnswer),
            typeof(FloorChestContentsRelay),
            typeof(NestedChestDepositRequest),
            typeof(InventorySnapshotV2Codec.Vector3Value)
        };

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal sealed class ChestMoveRequest
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = ChestMoveRequestSubtype;
            public uint OperationId;
            public uint ExpectedRevision;
            public long UniqueId;
            public string ObjId = string.Empty;
            public string CustomTag = string.Empty;
            public InventorySnapshotV2Codec.Vector3Value Position;
            public string ExpectedToken = string.Empty;
            public bool ToChest;
            public int Count;
            public string ItemJson = string.Empty;
        }

        // Nested campaign deposits cannot establish ownership from ItemJson.
        // This separate frame names an acknowledged personal checkpoint and an
        // exact indexed path into that checkpoint. PathListKinds uses 0 for the
        // primary list and 1 for the secondary list at each nested edge.
        internal sealed class NestedChestDepositRequest
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = NestedChestDepositRequestSubtype;
            public uint OperationId;
            public uint ExpectedRevision;
            public long UniqueId;
            public string ObjId = string.Empty;
            public string CustomTag = string.Empty;
            public InventorySnapshotV2Codec.Vector3Value Position;
            public string ExpectedToken = string.Empty;
            public bool ToChest = true;
            public int Count;
            public string ItemJson = string.Empty;
            public byte SourceKind;
            public uint CheckpointRevision;
            public uint WithdrawalReceiptOperationId;
            public bool RootSecondary;
            public ushort RootIndex;
            public byte[] PathListKinds = Array.Empty<byte>();
            public ushort[] PathIndices = Array.Empty<ushort>();
        }

        internal sealed class ChestMoveResult
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = ChestMoveResultSubtype;
            public ulong TargetSteamId;
            public uint OperationId;
            public bool Accepted;
            public uint Revision;
            public string Reason = string.Empty;
            public bool HasEntry;
            public long EntryUniqueId;
            public string EntryObjId = string.Empty;
            public string EntryCustomTag = string.Empty;
            public bool EntryIsLocalPlayerInventory;
            public InventorySnapshotV2Codec.Vector3Value EntryPosition;
            public string EntryItemJson = string.Empty;
            public List<string> EntrySecondaryItemJsons = new List<string>();
        }

        internal sealed class PersonalUseRequest
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = PersonalUseRequestSubtype;
            public uint OperationId;
            public uint CheckpointRevision;
            public string ItemId = string.Empty;
        }

        internal sealed class PersonalUseDecision
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = PersonalUseDecisionSubtype;
            public uint OperationId;
            public uint CheckpointRevision;
            public bool Accepted;
            public string Reason = string.Empty;
        }

        internal sealed class PersonalInventoryCheckpoint
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = PersonalInventoryCheckpointSubtype;
            public uint Revision;
            public string InventoryJson = string.Empty;
            public List<string> SecondaryItemJsons = new List<string>();
            public List<PersonalBagAcquisitionWitness> BagAcquisitions =
                new List<PersonalBagAcquisitionWitness>();
        }

        internal sealed class PersonalBagAcquisitionWitness
        {
            public string DropId = string.Empty;
            public bool RootSecondary;
            public ushort RootIndex;
            public string ItemJson = string.Empty;
        }

        internal sealed class PersonalInventoryCheckpointAck
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = PersonalInventoryCheckpointAckSubtype;
            public uint Revision;
            public List<string> ConfirmedBagAcquisitionDropIds = new List<string>();
        }

        // Phase A WP-14: the member's acknowledgement that it applied a rejected chest move (its optimistic
        // delta is back in its inventory). It names the operation only; the host matches it to its own record.
        internal sealed class ChestMoveResultAck
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = ChestMoveResultAckSubtype;
            public uint OperationId;
        }

        // Requester to host. The host never resolves a floor key by unique id or position (see DungeonFloorChests.cs).
        internal sealed class FloorChestMoveRequest
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = FloorChestMoveRequestSubtype;
            public uint OperationId;
            public uint ExpectedRevision;
            public string FloorKey = string.Empty;
            public string ExpectedToken = string.Empty;
            public bool ToChest;
            public int Count;
            public string ItemJson = string.Empty;
        }

        // Host to the floor's holder: the requester's move, with the requester's Steam id.
        internal sealed class FloorChestMoveForward
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = FloorChestMoveForwardSubtype;
            public ulong RequesterSteamId;
            public uint OperationId;
            public uint ExpectedRevision;
            public ulong HolderGeneration;
            public string FloorKey = string.Empty;
            public string ExpectedToken = string.Empty;
            public bool ToChest;
            public int Count;
            public string ItemJson = string.Empty;
        }

        // Holder to host, then host to the requester. Revision is the chest's revision after the decision.
        internal sealed class FloorChestMoveAnswer
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = FloorChestMoveAnswerSubtype;
            public ulong RequesterSteamId;
            public uint OperationId;
            public string FloorKey = string.Empty;
            public bool Accepted;
            public uint Revision;
            public ulong HolderGeneration;
            public string Reason = string.Empty;
        }

        // The holder's copy of one floor chest after a decision: its contents as item JSON, in slot order.
        internal sealed class FloorChestContentsRelay
        {
            public byte Version = InventoryOperationV3Codec.Version;
            public byte Subtype = FloorChestContentsRelaySubtype;
            public string FloorKey = string.Empty;
            public uint Revision;
            // The host-issued occupancy tenure and relay order. Holder Revision remains local to the holder.
            public ulong HolderSteamId;
            public ulong HolderGeneration;
            public ulong SnapshotSequence;
            public List<string> ItemJsons = new List<string>();
        }

        internal static bool EnsureFieldCoverage()
        {
            return StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3ChestMoveResultPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3PersonalUseRequestPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3PersonalUseDecisionPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3PersonalCheckpointPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3PersonalBagAcquisitionWitnessPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3PersonalCheckpointAckPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3ChestMoveResultAckPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3FloorChestMoveRequestPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3FloorChestMoveForwardPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3FloorChestMoveAnswerPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3FloorChestContentsRelayPayloadId) &&
                StateFieldManifest.HasValidManifest(StateFieldManifest.InventoryOperationV3NestedChestDepositRequestPayloadId) &&
                InventoryOperationV3WireProtocolVocabulary.EnsureAllCoverage(CoverageTypes);
        }

        internal static bool TryEncode(ChestMoveRequest request, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || !CanEncode(request)) return false;
            long budget = 2 + 4 + 4 + 8 + 12 + 1 + 4;
            if (!TryAddText(ref budget, request.ObjId) ||
                !TryAddText(ref budget, request.CustomTag) ||
                !TryAddText(ref budget, request.ExpectedToken) ||
                !TryAddText(ref budget, request.ItemJson) ||
                !WithinFrame(budget)) return false;

            return TryWrite(request.Version, request.Subtype, budget, writer =>
            {
                writer.Write(request.OperationId);
                writer.Write(request.ExpectedRevision);
                writer.Write(request.UniqueId);
                WriteText(writer, request.ObjId);
                WriteText(writer, request.CustomTag);
                WriteVector3(writer, request.Position);
                WriteText(writer, request.ExpectedToken);
                writer.Write(request.ToChest);
                writer.Write(request.Count);
                WriteText(writer, request.ItemJson);
            }, out payload);
        }

        internal static bool TryEncode(NestedChestDepositRequest request, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || !CanEncode(request)) return false;
            long budget = 2 + 4 + 4 + 8 + 12 + 1 + 4 + 1 + 4 + 4 + 1 + 2 + 1;
            if (!TryAddText(ref budget, request.ObjId) ||
                !TryAddText(ref budget, request.CustomTag) ||
                !TryAddText(ref budget, request.ExpectedToken) ||
                !TryAddText(ref budget, request.ItemJson)) return false;
            budget += (long)request.PathListKinds.Length * 3L;
            if (!WithinFrame(budget)) return false;

            return TryWrite(request.Version, request.Subtype, budget, writer =>
            {
                writer.Write(request.OperationId);
                writer.Write(request.ExpectedRevision);
                writer.Write(request.UniqueId);
                WriteText(writer, request.ObjId);
                WriteText(writer, request.CustomTag);
                WriteVector3(writer, request.Position);
                WriteText(writer, request.ExpectedToken);
                writer.Write(request.ToChest);
                writer.Write(request.Count);
                WriteText(writer, request.ItemJson);
                writer.Write(request.SourceKind);
                writer.Write(request.CheckpointRevision);
                writer.Write(request.WithdrawalReceiptOperationId);
                writer.Write(request.RootSecondary);
                writer.Write(request.RootIndex);
                writer.Write((byte)request.PathListKinds.Length);
                for (int i = 0; i < request.PathListKinds.Length; i++)
                {
                    writer.Write(request.PathListKinds[i]);
                    writer.Write(request.PathIndices[i]);
                }
            }, out payload);
        }

        internal static bool TryEncode(ChestMoveResult result, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || !CanEncode(result)) return false;
            long budget = 2 + 8 + 4 + 1 + 4 + 1;
            if (!TryAddText(ref budget, result.Reason)) return false;
            if (result.HasEntry)
            {
                budget += 8 + 1 + 12 + 4;
                if (!TryAddText(ref budget, result.EntryObjId) ||
                    !TryAddText(ref budget, result.EntryCustomTag) ||
                    !TryAddText(ref budget, result.EntryItemJson)) return false;
                for (int i = 0; i < result.EntrySecondaryItemJsons.Count; i++)
                    if (!TryAddText(ref budget, result.EntrySecondaryItemJsons[i]))
                        return false;
            }
            if (!WithinFrame(budget)) return false;

            return TryWrite(result.Version, result.Subtype, budget, writer =>
            {
                writer.Write(result.TargetSteamId);
                writer.Write(result.OperationId);
                writer.Write(result.Accepted);
                writer.Write(result.Revision);
                WriteText(writer, result.Reason);
                writer.Write(result.HasEntry);
                if (!result.HasEntry) return;
                writer.Write(result.EntryUniqueId);
                WriteText(writer, result.EntryObjId);
                WriteText(writer, result.EntryCustomTag);
                writer.Write(result.EntryIsLocalPlayerInventory);
                WriteVector3(writer, result.EntryPosition);
                WriteText(writer, result.EntryItemJson);
                writer.Write(result.EntrySecondaryItemJsons.Count);
                for (int i = 0; i < result.EntrySecondaryItemJsons.Count; i++)
                    WriteText(writer, result.EntrySecondaryItemJsons[i]);
            }, out payload);
        }

        internal static bool TryEncode(PersonalUseRequest request, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || request == null ||
                request.Version != Version || request.Subtype != PersonalUseRequestSubtype)
                return false;
            long budget = 2 + 4 + 4;
            if (!TryAddText(ref budget, request.ItemId) || !WithinFrame(budget))
                return false;
            return TryWrite(request.Version, request.Subtype, budget, writer =>
            {
                writer.Write(request.OperationId);
                writer.Write(request.CheckpointRevision);
                WriteText(writer, request.ItemId);
            }, out payload);
        }

        internal static bool TryEncode(PersonalUseDecision decision, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || decision == null ||
                decision.Version != Version || decision.Subtype != PersonalUseDecisionSubtype)
                return false;
            long budget = 2 + 4 + 4 + 1;
            if (!TryAddText(ref budget, decision.Reason) || !WithinFrame(budget))
                return false;
            return TryWrite(decision.Version, decision.Subtype, budget, writer =>
            {
                writer.Write(decision.OperationId);
                writer.Write(decision.CheckpointRevision);
                writer.Write(decision.Accepted);
                WriteText(writer, decision.Reason);
            }, out payload);
        }

        internal static bool TryEncode(PersonalInventoryCheckpoint checkpoint, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || !CanEncode(checkpoint)) return false;
            long budget = 2 + 4 + 4;
            if (!TryAddText(ref budget, checkpoint.InventoryJson)) return false;
            for (int i = 0; i < checkpoint.SecondaryItemJsons.Count; i++)
                if (!TryAddText(ref budget, checkpoint.SecondaryItemJsons[i]))
                    return false;
            budget += 1;
            for (int i = 0; i < checkpoint.BagAcquisitions.Count; i++)
            {
                PersonalBagAcquisitionWitness witness = checkpoint.BagAcquisitions[i];
                if (!TryAddText(ref budget, witness.DropId) ||
                    !TryAddText(ref budget, witness.ItemJson))
                    return false;
                budget += 1 + 2;
            }
            if (!WithinFrame(budget)) return false;
            return TryWrite(checkpoint.Version, checkpoint.Subtype, budget, writer =>
            {
                writer.Write(checkpoint.Revision);
                WriteText(writer, checkpoint.InventoryJson);
                writer.Write(checkpoint.SecondaryItemJsons.Count);
                for (int i = 0; i < checkpoint.SecondaryItemJsons.Count; i++)
                    WriteText(writer, checkpoint.SecondaryItemJsons[i]);
                writer.Write((byte)checkpoint.BagAcquisitions.Count);
                for (int i = 0; i < checkpoint.BagAcquisitions.Count; i++)
                {
                    PersonalBagAcquisitionWitness witness = checkpoint.BagAcquisitions[i];
                    WriteText(writer, witness.DropId);
                    writer.Write(witness.RootSecondary);
                    writer.Write(witness.RootIndex);
                    WriteText(writer, witness.ItemJson);
                }
            }, out payload);
        }

        internal static bool TryEncode(PersonalInventoryCheckpointAck ack, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || ack == null || ack.Version != Version ||
                ack.Subtype != PersonalInventoryCheckpointAckSubtype ||
                ack.ConfirmedBagAcquisitionDropIds == null ||
                ack.ConfirmedBagAcquisitionDropIds.Count > MaxPersonalBagAcquisitionWitnesses)
                return false;
            long budget = 2 + 4 + 1;
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (string dropId in ack.ConfirmedBagAcquisitionDropIds)
                if (!IsSaneBagAcquisitionDropId(dropId) || !unique.Add(dropId) ||
                    !TryAddText(ref budget, dropId))
                    return false;
            if (!WithinFrame(budget)) return false;
            return TryWrite(ack.Version, ack.Subtype, budget, writer =>
            {
                writer.Write(ack.Revision);
                writer.Write((byte)ack.ConfirmedBagAcquisitionDropIds.Count);
                for (int i = 0; i < ack.ConfirmedBagAcquisitionDropIds.Count; i++)
                    WriteText(writer, ack.ConfirmedBagAcquisitionDropIds[i]);
            }, out payload);
        }

        internal static bool TryEncode(ChestMoveResultAck ack, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || ack == null || ack.Version != Version ||
                ack.Subtype != ChestMoveResultAckSubtype)
                return false;
            const long budget = 2 + 4;
            return TryWrite(ack.Version, ack.Subtype, budget, writer =>
            {
                writer.Write(ack.OperationId);
            }, out payload);
        }

        internal static bool TryEncode(FloorChestMoveRequest request, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || request == null || request.Version != Version ||
                request.Subtype != FloorChestMoveRequestSubtype ||
                !DungeonFloorChestKey.IsWellFormed(request.FloorKey)) return false;
            long budget = 2 + 4 + 4 + 1 + 4;
            if (!TryAddText(ref budget, request.FloorKey) ||
                !TryAddText(ref budget, request.ExpectedToken) ||
                !TryAddText(ref budget, request.ItemJson) ||
                !WithinFrame(budget)) return false;
            return TryWrite(request.Version, request.Subtype, budget, writer =>
            {
                writer.Write(request.OperationId);
                writer.Write(request.ExpectedRevision);
                WriteText(writer, request.FloorKey);
                WriteText(writer, request.ExpectedToken);
                writer.Write(request.ToChest);
                writer.Write(request.Count);
                WriteText(writer, request.ItemJson);
            }, out payload);
        }

        internal static bool TryEncode(FloorChestMoveForward forward, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || forward == null || forward.Version != Version ||
                forward.Subtype != FloorChestMoveForwardSubtype ||
                !DungeonFloorChestKey.IsWellFormed(forward.FloorKey)) return false;
            long budget = 2 + 8 + 4 + 8 + 4 + 1 + 4;
            if (!TryAddText(ref budget, forward.FloorKey) ||
                !TryAddText(ref budget, forward.ExpectedToken) ||
                !TryAddText(ref budget, forward.ItemJson) ||
                !WithinFrame(budget)) return false;
            return TryWrite(forward.Version, forward.Subtype, budget, writer =>
            {
                writer.Write(forward.RequesterSteamId);
                writer.Write(forward.OperationId);
                writer.Write(forward.ExpectedRevision);
                writer.Write(forward.HolderGeneration);
                WriteText(writer, forward.FloorKey);
                WriteText(writer, forward.ExpectedToken);
                writer.Write(forward.ToChest);
                writer.Write(forward.Count);
                WriteText(writer, forward.ItemJson);
            }, out payload);
        }

        internal static bool TryEncode(FloorChestMoveAnswer answer, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || answer == null || answer.Version != Version ||
                answer.Subtype != FloorChestMoveAnswerSubtype ||
                !DungeonFloorChestKey.IsWellFormed(answer.FloorKey) ||
                !IsBoundedReason(answer.Reason)) return false;
            long budget = 2 + 8 + 4 + 1 + 4 + 8;
            if (!TryAddText(ref budget, answer.FloorKey) ||
                !TryAddText(ref budget, answer.Reason) ||
                !WithinFrame(budget)) return false;
            return TryWrite(answer.Version, answer.Subtype, budget, writer =>
            {
                writer.Write(answer.RequesterSteamId);
                writer.Write(answer.OperationId);
                WriteText(writer, answer.FloorKey);
                writer.Write(answer.Accepted);
                writer.Write(answer.Revision);
                writer.Write(answer.HolderGeneration);
                WriteText(writer, answer.Reason);
            }, out payload);
        }

        internal static bool TryEncode(FloorChestContentsRelay relay, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || relay == null || relay.Version != Version ||
                relay.Subtype != FloorChestContentsRelaySubtype ||
                !DungeonFloorChestKey.IsWellFormed(relay.FloorKey) ||
                relay.ItemJsons == null || relay.ItemJsons.Count > MaxFloorChestItems) return false;
            long budget = 2 + 4 + 4 + 8 + 8 + 8;
            if (!TryAddText(ref budget, relay.FloorKey)) return false;
            for (int i = 0; i < relay.ItemJsons.Count; i++)
                if (relay.ItemJsons[i] == null || !TryAddText(ref budget, relay.ItemJsons[i])) return false;
            if (!WithinFrame(budget)) return false;
            return TryWrite(relay.Version, relay.Subtype, budget, writer =>
            {
                WriteText(writer, relay.FloorKey);
                writer.Write(relay.Revision);
                writer.Write(relay.HolderSteamId);
                writer.Write(relay.HolderGeneration);
                writer.Write(relay.SnapshotSequence);
                writer.Write(relay.ItemJsons.Count);
                for (int i = 0; i < relay.ItemJsons.Count; i++)
                    WriteText(writer, relay.ItemJsons[i]);
            }, out payload);
        }

        internal static bool TryDecode(byte[] payload, out byte subtype, out object record)
        {
            subtype = 0;
            record = null;
            if (!EnsureFieldCoverage() || payload == null || payload.Length < 2 ||
                payload.Length > MaxFrameBytes)
                return false;

            try
            {
                using (var stream = new MemoryStream(payload, false))
                using (var reader = new BinaryReader(stream, StrictUtf8, true))
                {
                    if (reader.ReadByte() != Version) return false;
                    byte candidateSubtype = reader.ReadByte();
                    object candidate;
                    switch (candidateSubtype)
                    {
                        case ChestMoveRequestSubtype:
                            candidate = ReadChestMoveRequest(reader, stream);
                            break;
                        case ChestMoveResultSubtype:
                            candidate = ReadChestMoveResult(reader, stream);
                            break;
                        case PersonalUseRequestSubtype:
                            candidate = new PersonalUseRequest
                            {
                                Version = Version,
                                Subtype = candidateSubtype,
                                OperationId = reader.ReadUInt32(),
                                CheckpointRevision = reader.ReadUInt32(),
                                ItemId = ReadText(reader, stream)
                            };
                            break;
                        case PersonalUseDecisionSubtype:
                            candidate = new PersonalUseDecision
                            {
                                Version = Version,
                                Subtype = candidateSubtype,
                                OperationId = reader.ReadUInt32(),
                                CheckpointRevision = reader.ReadUInt32(),
                                Accepted = ReadBoolean(reader),
                                Reason = ReadText(reader, stream)
                            };
                            break;
                        case PersonalInventoryCheckpointSubtype:
                            candidate = ReadPersonalInventoryCheckpoint(reader, stream);
                            break;
                        case PersonalInventoryCheckpointAckSubtype:
                        {
                            var ack = new PersonalInventoryCheckpointAck
                            {
                                Version = Version,
                                Subtype = candidateSubtype,
                                Revision = reader.ReadUInt32()
                            };
                            int acquisitionCount = reader.ReadByte();
                            if (acquisitionCount > MaxPersonalBagAcquisitionWitnesses)
                                throw new InvalidDataException(
                                    "Too many confirmed personal bag acquisition IDs.");
                            var acquiredDropIds = new HashSet<string>(StringComparer.Ordinal);
                            for (int i = 0; i < acquisitionCount; i++)
                            {
                                string dropId = ReadText(reader, stream);
                                if (!IsSaneBagAcquisitionDropId(dropId) ||
                                    !acquiredDropIds.Add(dropId))
                                    throw new InvalidDataException(
                                        "Invalid personal bag acquisition ACK witness.");
                                ack.ConfirmedBagAcquisitionDropIds.Add(dropId);
                            }
                            candidate = ack;
                            break;
                        }
                        case ChestMoveResultAckSubtype:
                            candidate = new ChestMoveResultAck
                            {
                                Version = Version,
                                Subtype = candidateSubtype,
                                OperationId = reader.ReadUInt32()
                            };
                            break;
                        case FloorChestMoveRequestSubtype:
                            candidate = ReadFloorChestMoveRequest(reader, stream);
                            break;
                        case FloorChestMoveForwardSubtype:
                            candidate = ReadFloorChestMoveForward(reader, stream);
                            break;
                        case FloorChestMoveAnswerSubtype:
                            candidate = ReadFloorChestMoveAnswer(reader, stream);
                            break;
                        case FloorChestContentsRelaySubtype:
                            candidate = ReadFloorChestContentsRelay(reader, stream);
                            break;
                        case NestedChestDepositRequestSubtype:
                            candidate = ReadNestedChestDepositRequest(reader, stream);
                            break;
                        default:
                            return false;
                    }

                    if (stream.Position != stream.Length) return false;
                    subtype = candidateSubtype;
                    record = candidate;
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException ||
                                      ex is ArgumentException || ex is DecoderFallbackException ||
                                      ex is OverflowException)
            {
                subtype = 0;
                record = null;
                return false;
            }
        }

        private static ChestMoveRequest ReadChestMoveRequest(BinaryReader reader, Stream stream) =>
            new ChestMoveRequest
            {
                Version = Version,
                Subtype = ChestMoveRequestSubtype,
                OperationId = reader.ReadUInt32(),
                ExpectedRevision = reader.ReadUInt32(),
                UniqueId = reader.ReadInt64(),
                ObjId = ReadText(reader, stream),
                CustomTag = ReadText(reader, stream),
                Position = ReadVector3(reader),
                ExpectedToken = ReadText(reader, stream),
                ToChest = ReadBoolean(reader),
                Count = reader.ReadInt32(),
                ItemJson = ReadText(reader, stream)
            };

        private static ChestMoveResult ReadChestMoveResult(BinaryReader reader, Stream stream)
        {
            var result = new ChestMoveResult
            {
                Version = Version,
                Subtype = ChestMoveResultSubtype,
                TargetSteamId = reader.ReadUInt64(),
                OperationId = reader.ReadUInt32(),
                Accepted = ReadBoolean(reader),
                Revision = reader.ReadUInt32(),
                Reason = ReadText(reader, stream),
                HasEntry = ReadBoolean(reader)
            };
            if (result.HasEntry)
            {
                result.EntryUniqueId = reader.ReadInt64();
                result.EntryObjId = ReadText(reader, stream);
                result.EntryCustomTag = ReadText(reader, stream);
                result.EntryIsLocalPlayerInventory = ReadBoolean(reader);
                result.EntryPosition = ReadVector3(reader);
                result.EntryItemJson = ReadText(reader, stream);
                int count = ReadCount(reader, stream, MaxSecondaryItems);
                result.EntrySecondaryItemJsons = new List<string>(count);
                for (int i = 0; i < count; i++)
                    result.EntrySecondaryItemJsons.Add(ReadText(reader, stream));
            }
            return result;
        }

        private static PersonalInventoryCheckpoint ReadPersonalInventoryCheckpoint(
            BinaryReader reader, Stream stream)
        {
            uint revision = reader.ReadUInt32();
            string inventoryJson = ReadText(reader, stream);
            int count = ReadCount(reader, stream, MaxSecondaryItems);
            var secondary = new List<string>(count);
            for (int i = 0; i < count; i++)
                secondary.Add(ReadText(reader, stream));
            int acquisitionCount = reader.ReadByte();
            if (acquisitionCount > MaxPersonalBagAcquisitionWitnesses)
                throw new InvalidDataException("Too many personal bag acquisition witnesses.");
            var acquisitions = new List<PersonalBagAcquisitionWitness>(acquisitionCount);
            var uniqueDropIds = new HashSet<string>(StringComparer.Ordinal);
            var uniqueRoots = new HashSet<int>();
            for (int i = 0; i < acquisitionCount; i++)
            {
                string dropId = ReadText(reader, stream);
                bool rootSecondary = ReadBoolean(reader);
                ushort rootIndex = reader.ReadUInt16();
                string itemJson = ReadText(reader, stream);
                var witness = new PersonalBagAcquisitionWitness
                {
                    DropId = dropId,
                    RootSecondary = rootSecondary,
                    RootIndex = rootIndex,
                    ItemJson = itemJson
                };
                int rootKey = rootIndex | (rootSecondary ? 0x10000 : 0);
                if (!CanEncode(witness) || !uniqueDropIds.Add(dropId) ||
                    !uniqueRoots.Add(rootKey))
                    throw new InvalidDataException("Invalid personal bag acquisition witness.");
                acquisitions.Add(witness);
            }
            return new PersonalInventoryCheckpoint
            {
                Version = Version,
                Subtype = PersonalInventoryCheckpointSubtype,
                Revision = revision,
                InventoryJson = inventoryJson,
                SecondaryItemJsons = secondary,
                BagAcquisitions = acquisitions
            };
        }

        private static FloorChestMoveRequest ReadFloorChestMoveRequest(BinaryReader reader, Stream stream)
        {
            var record = new FloorChestMoveRequest
            {
                Version = Version,
                Subtype = FloorChestMoveRequestSubtype,
                OperationId = reader.ReadUInt32(),
                ExpectedRevision = reader.ReadUInt32(),
                FloorKey = ReadFloorKey(reader, stream)
            };
            record.ExpectedToken = ReadText(reader, stream);
            record.ToChest = ReadBoolean(reader);
            record.Count = reader.ReadInt32();
            record.ItemJson = ReadText(reader, stream);
            return record;
        }

        private static FloorChestMoveForward ReadFloorChestMoveForward(BinaryReader reader, Stream stream)
        {
            var record = new FloorChestMoveForward
            {
                Version = Version,
                Subtype = FloorChestMoveForwardSubtype,
                RequesterSteamId = reader.ReadUInt64(),
                OperationId = reader.ReadUInt32(),
                ExpectedRevision = reader.ReadUInt32(),
                HolderGeneration = reader.ReadUInt64()
            };
            record.FloorKey = ReadFloorKey(reader, stream);
            record.ExpectedToken = ReadText(reader, stream);
            record.ToChest = ReadBoolean(reader);
            record.Count = reader.ReadInt32();
            record.ItemJson = ReadText(reader, stream);
            return record;
        }

        private static FloorChestMoveAnswer ReadFloorChestMoveAnswer(BinaryReader reader, Stream stream)
        {
            var record = new FloorChestMoveAnswer
            {
                Version = Version,
                Subtype = FloorChestMoveAnswerSubtype,
                RequesterSteamId = reader.ReadUInt64(),
                OperationId = reader.ReadUInt32()
            };
            record.FloorKey = ReadFloorKey(reader, stream);
            record.Accepted = ReadBoolean(reader);
            record.Revision = reader.ReadUInt32();
            record.HolderGeneration = reader.ReadUInt64();
            record.Reason = ReadReason(reader, stream);
            return record;
        }

        private static FloorChestContentsRelay ReadFloorChestContentsRelay(BinaryReader reader, Stream stream)
        {
            var record = new FloorChestContentsRelay
            {
                Version = Version,
                Subtype = FloorChestContentsRelaySubtype
            };
            record.FloorKey = ReadFloorKey(reader, stream);
            record.Revision = reader.ReadUInt32();
            record.HolderSteamId = reader.ReadUInt64();
            record.HolderGeneration = reader.ReadUInt64();
            record.SnapshotSequence = reader.ReadUInt64();
            int count = ReadCount(reader, stream, MaxFloorChestItems);
            for (int i = 0; i < count; i++)
                record.ItemJsons.Add(ReadText(reader, stream));
            return record;
        }

        private static NestedChestDepositRequest ReadNestedChestDepositRequest(
            BinaryReader reader, Stream stream)
        {
            var record = new NestedChestDepositRequest
            {
                Version = Version,
                Subtype = NestedChestDepositRequestSubtype,
                OperationId = reader.ReadUInt32(),
                ExpectedRevision = reader.ReadUInt32(),
                UniqueId = reader.ReadInt64(),
                ObjId = ReadText(reader, stream),
                CustomTag = ReadText(reader, stream),
                Position = ReadVector3(reader),
                ExpectedToken = ReadText(reader, stream),
                ToChest = ReadBoolean(reader),
                Count = reader.ReadInt32(),
                ItemJson = ReadText(reader, stream),
                SourceKind = reader.ReadByte(),
                CheckpointRevision = reader.ReadUInt32(),
                WithdrawalReceiptOperationId = reader.ReadUInt32(),
                RootSecondary = ReadBoolean(reader),
                RootIndex = reader.ReadUInt16()
            };
            byte count = reader.ReadByte();
            if (count > MaxNestedChestDepositPathDepth ||
                (long)count * 3L > stream.Length - stream.Position)
                throw new InvalidDataException("Invalid nested chest source path length.");
            record.PathListKinds = new byte[count];
            record.PathIndices = new ushort[count];
            for (int i = 0; i < count; i++)
            {
                record.PathListKinds[i] = reader.ReadByte();
                record.PathIndices[i] = reader.ReadUInt16();
            }
            if (!CanEncode(record))
                throw new InvalidDataException("Invalid nested chest deposit source witness.");
            return record;
        }

        // A floor key is read as text and must then be a well-formed key (bounded, canonical fields).
        private static string ReadFloorKey(BinaryReader reader, Stream stream)
        {
            string key = ReadText(reader, stream);
            if (!DungeonFloorChestKey.IsWellFormed(key))
                throw new InvalidDataException("Malformed floor chest key.");
            return key;
        }

        private static string ReadReason(BinaryReader reader, Stream stream)
        {
            string reason = ReadText(reader, stream);
            if (!IsBoundedReason(reason))
                throw new InvalidDataException("Floor chest reason exceeds its bound.");
            return reason;
        }

        private static bool IsBoundedReason(string reason)
        {
            if (reason == null) return false;
            try
            {
                return StrictUtf8.GetByteCount(reason) <= MaxFloorChestReasonBytes;
            }
            catch (EncoderFallbackException)
            {
                return false;
            }
        }

        private static bool CanEncode(ChestMoveRequest request) => request != null &&
            request.Version == Version && request.Subtype == ChestMoveRequestSubtype &&
            IsFinite(request.Position.X) && IsFinite(request.Position.Y) &&
            IsFinite(request.Position.Z);

        private static bool CanEncode(NestedChestDepositRequest request)
        {
            if (request == null || request.Version != Version ||
                request.Subtype != NestedChestDepositRequestSubtype ||
                !request.ToChest || request.SourceKind > NestedChestDepositWithdrawalReceiptSource ||
                (request.SourceKind == NestedChestDepositCheckpointSource &&
                 (request.CheckpointRevision == 0U || request.WithdrawalReceiptOperationId != 0U)) ||
                (request.SourceKind == NestedChestDepositWithdrawalReceiptSource &&
                 (request.CheckpointRevision != 0U || request.WithdrawalReceiptOperationId == 0U)) ||
                request.PathListKinds == null || request.PathIndices == null ||
                request.PathListKinds.Length != request.PathIndices.Length ||
                request.PathListKinds.Length > MaxNestedChestDepositPathDepth ||
                request.RootIndex > MaxNestedChestDepositPathIndex ||
                !IsFinite(request.Position.X) || !IsFinite(request.Position.Y) ||
                !IsFinite(request.Position.Z))
                return false;
            for (int i = 0; i < request.PathListKinds.Length; i++)
                if (request.PathListKinds[i] > 1 ||
                    request.PathIndices[i] > MaxNestedChestDepositPathIndex)
                    return false;
            return true;
        }

        private static bool CanEncode(ChestMoveResult result)
        {
            if (result == null || result.Version != Version ||
                result.Subtype != ChestMoveResultSubtype ||
                result.EntrySecondaryItemJsons == null ||
                result.EntrySecondaryItemJsons.Count > MaxSecondaryItems)
                return false;
            return !result.HasEntry ||
                (IsFinite(result.EntryPosition.X) && IsFinite(result.EntryPosition.Y) &&
                 IsFinite(result.EntryPosition.Z));
        }

        private static bool CanEncode(PersonalInventoryCheckpoint checkpoint)
        {
            if (checkpoint == null || checkpoint.Version != Version ||
                checkpoint.Subtype != PersonalInventoryCheckpointSubtype ||
                checkpoint.SecondaryItemJsons == null ||
                checkpoint.SecondaryItemJsons.Count > MaxSecondaryItems ||
                checkpoint.BagAcquisitions == null ||
                checkpoint.BagAcquisitions.Count > MaxPersonalBagAcquisitionWitnesses)
                return false;
            var uniqueDropIds = new HashSet<string>(StringComparer.Ordinal);
            var uniqueRoots = new HashSet<int>();
            foreach (PersonalBagAcquisitionWitness witness in checkpoint.BagAcquisitions)
            {
                int rootKey = witness == null
                    ? -1
                    : witness.RootIndex | (witness.RootSecondary ? 0x10000 : 0);
                if (!CanEncode(witness) || !uniqueDropIds.Add(witness.DropId) ||
                    !uniqueRoots.Add(rootKey))
                    return false;
            }
            return true;
        }

        private static bool CanEncode(PersonalBagAcquisitionWitness witness) =>
            witness != null && IsSaneBagAcquisitionDropId(witness.DropId) &&
            !string.IsNullOrEmpty(witness.ItemJson) &&
            witness.RootIndex <= MaxNestedChestDepositPathIndex;

        internal static bool IsSaneBagAcquisitionDropId(string dropId)
        {
            if (string.IsNullOrEmpty(dropId) ||
                dropId.Length > MaxPersonalBagAcquisitionDropIdBytes)
                return false;
            int colon = dropId.IndexOf(':');
            if (colon <= 0 || colon >= dropId.Length - 1 ||
                !ulong.TryParse(dropId.Substring(0, colon),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out ulong owner) ||
                owner == 0UL ||
                !uint.TryParse(dropId.Substring(colon + 1),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out uint serial) ||
                serial == 0U)
                return false;
            return string.Equals(dropId,
                owner.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
                serial.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
        }

        private static bool TryWrite(byte version, byte subtype, long predictedLength,
            Action<BinaryWriter> writeBody, out byte[] payload)
        {
            payload = null;
            if (version != Version || subtype < ChestMoveRequestSubtype ||
                subtype > NestedChestDepositRequestSubtype ||
                !WithinFrame(predictedLength) || writeBody == null) return false;
            try
            {
                using (var stream = new MemoryStream((int)predictedLength))
                using (var writer = new BinaryWriter(stream, StrictUtf8, true))
                {
                    writer.Write(version);
                    writer.Write(subtype);
                    writeBody(writer);
                    writer.Flush();
                    if (stream.Length != predictedLength ||
                        stream.Length > MaxFrameBytes)
                        return false;
                    payload = stream.ToArray();
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException ||
                                      ex is ArgumentException || ex is EncoderFallbackException ||
                                      ex is OverflowException)
            {
                return false;
            }
        }

        private static bool TryAddText(ref long budget, string value)
        {
            string text = value ?? string.Empty;
            if (text.Length > MaxFrameBytes) return false;
            int bytes;
            try { bytes = StrictUtf8.GetByteCount(text); }
            catch (EncoderFallbackException) { return false; }
            budget += SevenBitLength(bytes) + bytes;
            return WithinFrame(budget);
        }

        private static int SevenBitLength(int value)
        {
            int bytes = 1;
            uint remaining = (uint)value;
            while (remaining >= 0x80U)
            {
                bytes++;
                remaining >>= 7;
            }
            return bytes;
        }

        private static string ReadText(BinaryReader reader, Stream stream)
        {
            int byteLength = ReadCanonicalLength(reader);
            if (byteLength > MaxFrameBytes || byteLength > stream.Length - stream.Position)
                throw new InvalidDataException("Inventory operation text exceeds its bounded frame.");
            byte[] bytes = reader.ReadBytes(byteLength);
            if (bytes.Length != byteLength)
                throw new EndOfStreamException("Truncated inventory operation text.");
            return StrictUtf8.GetString(bytes);
        }

        private static int ReadCanonicalLength(BinaryReader reader)
        {
            uint value = 0U;
            for (int index = 0; index < 5; index++)
            {
                byte current = reader.ReadByte();
                if (index == 4 && (current & 0xF0) != 0)
                    throw new InvalidDataException("Inventory operation string length overflows Int32.");
                value |= (uint)(current & 0x7F) << (index * 7);
                if ((current & 0x80) == 0)
                {
                    if (index > 0 && value < (1U << (index * 7)))
                        throw new InvalidDataException("Noncanonical inventory operation string length.");
                    if (value > int.MaxValue)
                        throw new InvalidDataException("Inventory operation string length exceeds Int32.");
                    return (int)value;
                }
            }
            throw new InvalidDataException("Inventory operation string length is too long.");
        }

        private static int ReadCount(BinaryReader reader, Stream stream, int maximum)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > maximum ||
                (long)count * 1L > stream.Length - stream.Position)
                throw new InvalidDataException("Invalid inventory operation item count.");
            return count;
        }

        private static bool ReadBoolean(BinaryReader reader)
        {
            byte value = reader.ReadByte();
            if (value > 1)
                throw new InvalidDataException("Noncanonical inventory operation boolean.");
            return value == 1;
        }

        private static void WriteText(BinaryWriter writer, string value) =>
            writer.Write(value ?? string.Empty);

        private static void WriteVector3(BinaryWriter writer,
            InventorySnapshotV2Codec.Vector3Value value)
        {
            writer.Write(value.X);
            writer.Write(value.Y);
            writer.Write(value.Z);
        }

        private static InventorySnapshotV2Codec.Vector3Value ReadVector3(BinaryReader reader)
        {
            var value = new InventorySnapshotV2Codec.Vector3Value
            {
                X = reader.ReadSingle(),
                Y = reader.ReadSingle(),
                Z = reader.ReadSingle()
            };
            if (!IsFinite(value.X) || !IsFinite(value.Y) || !IsFinite(value.Z))
                throw new InvalidDataException("Inventory operation position is not finite.");
            return value;
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) &&
            !float.IsInfinity(value);

        private static bool WithinFrame(long length) => length > 0 &&
            length <= MaxFrameBytes;
    }

    /// <summary>
    /// Executable parse/admit/preflight/dispatch ordering used by the live v3
    /// receiver. The callbacks are narrow manager/native boundaries; no handler
    /// is invoked until the entire bounded frame and relevant Item trees pass.
    /// </summary>
    internal static class InventoryOperationV3ReceiveFlow
    {
        // Hot retry paths may remain blocked by a persistent local schema
        // refusal. Report that state once, then reopen the warning after the
        // schema recovers so a later independent refusal is still visible.
        internal static bool ShouldReportSchemaRefusalOnce(
            bool schemaAvailable, ref bool alreadyReported)
        {
            if (schemaAvailable)
            {
                alreadyReported = false;
                return false;
            }

            if (alreadyReported) return false;
            alreadyReported = true;
            return true;
        }

        // When an otherwise-applicable online personal operation cannot prove
        // that its packet schema is available, callers must continue suppressing
        // vanilla rather than silently bypassing host validation.
        internal static bool TryRequirePersonalUseSchema(
            bool schemaAvailable, out bool suppressVanilla)
        {
            suppressVanilla = !schemaAvailable;
            return schemaAvailable;
        }

        internal static bool TryDispatch(byte[] payload,
            Func<byte, bool> isDirectionAdmitted,
            Func<byte, object, bool> validateItemTrees,
            Action<byte, object> dispatch)
        {
            if (isDirectionAdmitted == null || validateItemTrees == null || dispatch == null ||
                !InventoryOperationV3Codec.TryDecode(payload, out byte subtype, out object record))
                return false;
            if (!isDirectionAdmitted(subtype)) return false;
            if (!validateItemTrees(subtype, record)) return false;
            // Direction and Item preflight are production boundaries; do not
            // carry an earlier shape verdict across callbacks or future schema
            // invalidation before the operation handler is entered.
            if (!InventoryOperationV3Codec.EnsureFieldCoverage()) return false;
            dispatch(subtype, record);
            return true;
        }
    }
}
