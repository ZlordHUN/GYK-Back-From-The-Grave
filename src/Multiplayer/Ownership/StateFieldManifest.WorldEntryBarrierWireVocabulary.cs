using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent scalar vocabulary for the existing WorldEntryBarrier v1
    /// frame. The byte after the shared header is bounded session-control
    /// phase, not campaign data; Prepare and Release end there. The Prepared
    /// report alone continues with the five scalars of the member's
    /// installed-checkpoint receipt, which the host compares with its own
    /// expectation before Release. Sender role, authenticated peer, session
    /// and retained attempt are enforced by the transport.
    /// </summary>
    internal static class WorldEntryBarrierWireProtocolVocabulary
    {
        private const string CodecFile = "Multiplayer/Session/WorldEntryLoadCodec.cs";
        private const string MessageOpFile = "Network/Protocol/MessageOp.cs";
        private const string TransportFile = "Network/Steam/SteamP2PManager.WorldEntry.cs";
        private const string RunningJoinFile = "Network/Steam/SteamP2PManager.RunningGameJoin.cs";
        private const string HostGateFile = "Multiplayer/Session/GameLoadSync.WorldEntry.cs";
        private const string PreparedReportCondition = "Prepared report only";
        // Every barrier frame carries the first eight scalars. Only the Prepared
        // report carries the last five, in this wire order: the receipt the host
        // compares.
        private static readonly string[] Fields =
        {
            "Opcode", "Version", "LobbyId", "HostSteamId", "SessionEpoch", "WorldGenerationId", "LoadId", "Phase",
            "ReceiptKind", "CampaignId", "Revision", "ManifestHash", "OwnRecordDigest"
        };

        internal static bool IsPayload(string payloadId) => string.Equals(
            payloadId?.Trim(), StateFieldManifest.WorldEntryBarrierFramePayloadId,
            StringComparison.OrdinalIgnoreCase);

        internal static bool IsExactLogicalField(string payloadId, string fieldName)
        {
            if (!IsPayload(payloadId)) return false;
            for (int i = 0; i < Fields.Length; i++)
                if (string.Equals(Fields[i], fieldName, StringComparison.Ordinal)) return true;
            return false;
        }

        internal static bool EnsureCoverage() =>
            StateFieldManifest.Validate(StateFieldManifest.WorldEntryBarrierFramePayloadId).Length == 0;

        internal static StateFieldDiagnostic[] ValidateManifest(
            string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName,
                            "a WorldEntryBarrier scalar is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }

            foreach (string field in Fields)
            {
                if (!actual.TryGetValue(field, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, field, "the pinned WorldEntryBarrier frame requires this scalar"));
                    continue;
                }

                string expectedCapture = ExpectedCapture(field);
                string expectedCodec = ExpectedCodec(field);
                string expectedCondition = IsReceiptField(field) ? PreparedReportCondition : string.Empty;
                if (rule.Ownership != StateOwnershipKind.SessionRuntime ||
                    rule.Lane != StateFieldLane.Envelope ||
                    rule.Disposition != StateFieldDisposition.ConsumeAsFraming ||
                    !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.WorldEntryBarrierWireField ||
                    !string.Equals(rule.AnchorName, field, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, expectedCapture, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, expectedCodec, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, CodecFile, StringComparison.Ordinal) ||
                    !string.IsNullOrEmpty(rule.InstallToken) ||
                    !string.IsNullOrEmpty(rule.InstallFile) ||
                    !string.Equals(rule.SerializationCondition, expectedCondition, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, field,
                        "the WorldEntryBarrier scalar owner, framing disposition, source roles, wire condition, or exact anchor changed"));
                actual.Remove(field);
            }
            foreach (var unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "the scalar is outside the frozen WorldEntryBarrier v1 frame"));
            return diagnostics.ToArray();
        }

        private static bool IsReceiptField(string field) =>
            field == "ReceiptKind" || field == "CampaignId" || field == "Revision" ||
            field == "ManifestHash" || field == "OwnRecordDigest";

        private static string ExpectedCapture(string field)
        {
            switch (field)
            {
                case "Opcode": return "Op.WorldEntryBarrier";
                case "Version": return "Version";
                case "Phase": return "phase";
                case "ReceiptKind": return "receipt.HasCampaign";
                case "CampaignId": return "receipt.CampaignId";
                case "Revision": return "receipt.Revision";
                case "ManifestHash": return "receipt.GetManifestHash()";
                case "OwnRecordDigest": return "receipt.GetOwnRecordDigest()";
                default: return "attempt." + field;
            }
        }

        private static string ExpectedCodec(string field)
        {
            switch (field)
            {
                case "Opcode": return "new MsgWriter(Op.WorldEntryBarrier, BarrierBytes)";
                case "Version": return "writer.Write(Version);";
                case "Phase": return "writer.Write((byte)phase);";
                case "ReceiptKind": return "writer.Write((byte)(receipt.HasCampaign ? 1 : 0));";
                case "CampaignId": return "writer.WriteRaw(receipt.CampaignId.ToByteArray());";
                case "Revision": return "writer.Write(receipt.Revision);";
                case "ManifestHash": return "writer.WriteRaw(receipt.GetManifestHash());";
                case "OwnRecordDigest": return "writer.WriteRaw(receipt.GetOwnRecordDigest());";
                default: return "writer.Write(attempt." + field + ");";
            }
        }

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(
            Func<string, string> readSource)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (readSource == null)
            {
                diagnostics.Add(Missing(string.Empty, "no source reader was supplied"));
                return diagnostics.ToArray();
            }

            string codec = Read(readSource, CodecFile, "WorldEntryBarrier codec", diagnostics);
            string ops = Read(readSource, MessageOpFile, "application opcode", diagnostics);
            string transport = Read(readSource, TransportFile, "initial Barrier transport", diagnostics);
            string runningJoin = Read(readSource, RunningJoinFile, "running-join Barrier continuation", diagnostics);
            string hostGate = Read(readSource, HostGateFile, "host Prepared receipt gate", diagnostics);
            if (codec == null || ops == null || transport == null || runningJoin == null || hostGate == null)
                return diagnostics.ToArray();

            string writer = MethodBody(codec, "public static byte[] WriteBarrier(");
            Require(writer, "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "Barrier writer schema guard", diagnostics);
            Require(writer, "new MsgWriter(Op.WorldEntryBarrier, BarrierBytes)",
                "Barrier opcode writer", diagnostics);
            Require(writer, "WriteHeader(writer, attempt);",
                "Barrier shared-header writer binding", diagnostics);
            Require(writer, "writer.Write((byte)phase);", "Barrier phase writer", diagnostics);
            Require(codec, "public const byte Version = 1;", "fixed v1 protocol version", diagnostics);
            Require(codec, "public const int CommonHeaderBytes = 42;",
                "42-byte shared header includes host-issued world generation", diagnostics);
            Require(codec, "public const int BarrierBytes = CommonHeaderBytes + 1;",
                "fixed 43-byte Barrier frame", diagnostics);
            Require(ops, "WorldEntryBarrier = 105", "WorldEntryBarrier application opcode", diagnostics);

            string writeHeader = MethodBody(codec, "private static void WriteHeader(");
            RequireOrdered(writeHeader, new[]
            {
                "writer.Write(Version);", "writer.Write(attempt.LobbyId);",
                "writer.Write(attempt.HostSteamId);", "writer.Write(attempt.SessionEpoch);",
                "writer.Write(attempt.WorldGenerationId);",
                "writer.Write(attempt.LoadId);"
            }, "Barrier shared-header scalar order", diagnostics);

            string reader = MethodBody(codec, "public static bool TryReadBarrier(");
            Require(reader, "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "Barrier reader schema guards", diagnostics);
            Require(reader, "reader.Length != BarrierBytes", "Barrier reader exact size", diagnostics);
            Require(reader, "!IsValidPhase(value)", "Barrier bounded phase reader", diagnostics);
            RequireOrdered(reader, new[]
            {
                "!TryReadMatchingHeader(ref reader, expectedAttempt)", "reader.ReadByte();",
                "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()", "phase = (WorldEntryBarrierPhase)value;"
            }, "Barrier phase publication after final schema proof", diagnostics);

            string tryReadHeader = MethodBody(codec, "private static bool TryReadHeader(");
            RequireOrdered(tryReadHeader, new[]
            {
                "reader.ReadByte() != Version", "lobby = reader.ReadUInt64();",
                "host = reader.ReadUInt64();", "epoch = reader.ReadUInt64();",
                "generation = reader.ReadUInt64();",
                "load = reader.ReadUInt64();"
            }, "Barrier shared-header reader order", diagnostics);
            string matchHeader = MethodBody(codec, "private static bool TryReadMatchingHeader(");
            RequireOrdered(matchHeader, new[]
            {
                "lobby == expected.LobbyId", "host == expected.HostSteamId",
                "epoch == expected.SessionEpoch", "generation == expected.WorldGenerationId",
                "load == expected.LoadId"
            }, "Barrier exact admitted-attempt comparison", diagnostics);

            // The Prepared report: the same header and phase byte, then the five
            // receipt scalars in their one wire order, at one canonical length.
            RequireOrdered(codec, new[]
            {
                "public const int PreparedReceiptBytes = 1 + WorldEntryInstalledReceipt.GuidBytes +",
                "sizeof(ulong) + 2 * WorldEntryInstalledReceipt.HashBytes;",
                "public const int PreparedBytes = BarrierBytes + PreparedReceiptBytes;"
            }, "fixed Prepared report size", diagnostics);
            string preparedWriter = MethodBody(codec, "public static byte[] WritePrepared(");
            RequireOrdered(preparedWriter, new[]
            {
                "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "new MsgWriter(Op.WorldEntryBarrier, PreparedBytes)",
                "WriteHeader(writer, attempt);",
                "writer.Write((byte)WorldEntryBarrierPhase.Prepared);",
                ExpectedCodec("ReceiptKind"), ExpectedCodec("CampaignId"), ExpectedCodec("Revision"),
                ExpectedCodec("ManifestHash"), ExpectedCodec("OwnRecordDigest"),
                "return writer.ToArray();"
            }, "Prepared report writer order", diagnostics);
            string preparedReader = MethodBody(codec, "public static bool TryReadPrepared(");
            RequireOrdered(preparedReader, new[]
            {
                "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "reader.Op != Op.WorldEntryBarrier",
                "reader.Length != PreparedBytes", "reader.Remaining != PreparedBytes - 1",
                "!TryReadMatchingHeader(ref reader, expectedAttempt)",
                "reader.ReadByte() != (byte)WorldEntryBarrierPhase.Prepared",
                "byte kind = reader.ReadByte();",
                "byte[] campaign = reader.ReadRawBytes(WorldEntryInstalledReceipt.GuidBytes);",
                "ulong revision = reader.ReadUInt64();",
                "byte[] manifest = reader.ReadRawBytes(WorldEntryInstalledReceipt.HashBytes);",
                "byte[] ownRecord = reader.ReadRawBytes(WorldEntryInstalledReceipt.HashBytes);",
                "kind > 1", "reader.Remaining != 0",
                "if (kind == 0)",
                "revision != 0UL", "!WorldEntryInstalledReceipt.IsAllZero(campaign)",
                "!WorldEntryInstalledReceipt.IsAllZero(manifest)",
                "!WorldEntryInstalledReceipt.IsAllZero(ownRecord)",
                "decoded = WorldEntryInstalledReceipt.NoCampaign;",
                "WorldEntryInstalledReceipt.TryCreate(new Guid(campaign), revision,",
                "manifest, ownRecord, out decoded)",
                "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "receipt = decoded;"
            }, "Prepared report reader order", diagnostics);

            // The comparison site: the host judges each reported receipt before it
            // holds it, and judges every held receipt again before the Release.
            string judge = MethodBody(hostGate, "private string JudgeWorldEntryReceipt(");
            Require(judge, "WorldEntryReceiptCheck.Compare(expected, reported)",
                "host Prepared receipt comparison", diagnostics);
            string acceptReceipt = MethodBody(hostGate, "private bool AcceptPreparedReceipt(");
            RequireOrdered(acceptReceipt, new[]
            {
                "string refusal = JudgeWorldEntryReceipt(sender, attempt, reported);",
                "FailWorldEntry(refusal, cycle);",
                "preparedReceiptSlots[slot] = reported;"
            }, "host judges a Prepared receipt before holding it", diagnostics);
            string verifyReceipts = MethodBody(hostGate,
                "private bool VerifyPreparedReceiptsBeforeRelease(");
            Require(verifyReceipts, "JudgeWorldEntryReceipt(member, attempt, accepted)",
                "host release check judges every held receipt", diagnostics);
            string releaseGate = MethodBody(hostGate, "private void TryReleaseWorldEntryBarrier()");
            RequireOrdered(releaseGate, new[]
            {
                "if (!VerifyPreparedReceiptsBeforeRelease(attempt, cycle)) return;",
                "worldEntryReleaseSent = true;",
                "BroadcastWorldEntryBarrier(",
                "attempt, WorldEntryBarrierPhase.Release, reliableFallback: true);"
            }, "host verifies held receipts before the Release broadcast", diagnostics);

            string broadcast = MethodBody(transport, "public void BroadcastWorldEntryBarrier(");
            Require(broadcast, "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "Barrier broadcast preflight", diagnostics);
            Require(broadcast, "for (int i = 0; i < 3; i++)",
                "Barrier unreliable retry count remains three", diagnostics);
            Require(broadcast, "SendWorldEntryToRoster(attempt, message, EP2PSend.k_EP2PSendUnreliable",
                "Barrier frozen-roster unreliable handoff", diagnostics);
            string sendRoster = MethodBody(transport, "private void SendWorldEntryToRoster(");
            Require(sendRoster, "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "Barrier per-opcode roster send policy", diagnostics);
            Require(sendRoster, "reliable.TryQueueGuardedBatch(",
                "Barrier guarded reliable queue admission", diagnostics);
            Require(sendRoster, "SendBinaryImmediate(",
                "Barrier final passive proof before unreliable native handoff", diagnostics);
            Require(sendRoster, "IsWorldEntryBarrierQueueProofCurrent(",
                "Barrier passive exact target/session proof", diagnostics);
            string immediate = MethodBody(transport,
                "private bool IsWorldEntryBarrierImmediateSendPrepared(");
            RequireOrdered(immediate, new[]
            {
                "IsCurrentWorldEntryAttempt(attempt)",
                "IsWorldEntryBarrierPeerPrepared(peer, session, lobby, phase)",
                "IsCurrentWorldEntryAttempt(attempt)",
                "IsWorldEntryBarrierQueueProofCurrent("
            }, "Barrier callback-capable actor authentication before passive native-sink proof", diagnostics);
            string receive = MethodBody(transport,
                "private void HandleWorldEntryBarrierMessage(CSteamID senderID, ref MsgReader reader)");
            Require(receive, "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "Barrier receive preflight and per-subscriber revalidation", diagnostics);
            Require(receive, "IsWorldEntryPeerCurrent(senderID, attempt)",
                "Barrier authenticated current-peer target", diagnostics);
            Require(receive, "WorldEntryLoadCodec.TryReadPrepared(ref reader, attempt, out receipt)",
                "Prepared report decoded with its installed-checkpoint receipt", diagnostics);

            string prepared = MethodBody(transport,
                "public void SendWorldEntryPreparedToHost(WorldEntryLoadAttempt attempt, WorldEntryInstalledReceipt receipt)");
            Require(prepared, "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "Prepared sender exact Barrier schema", diagnostics);
            Require(prepared, "SendBinaryImmediate(",
                "Prepared final passive proof before native handoff", diagnostics);
            Require(prepared, "IsWorldEntryBarrierImmediateSendPrepared(",
                "Prepared actor reauthentication before every native retry", diagnostics);
            Require(prepared, "WorldEntryLoadCodec.WritePrepared(attempt, receipt)",
                "Prepared sender frames its installed-checkpoint receipt", diagnostics);

            string receiveLate = MethodBody(runningJoin,
                "internal bool TryHandleRunningGameJoinBarrier(");
            Require(receiveLate, "accepted.Peer != sender", "late Prepared authenticated exact sender", diagnostics);
            Require(receiveLate, "WorldEntryLoadCodec.TryReadPrepared(ref reader, accepted.Attempt,",
                "late Prepared decodes the report frame", diagnostics);
            Require(receiveLate, "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "late Prepared schema proof before Release publication", diagnostics);
            Require(receiveLate, "accepted.ReleaseSent = true;",
                "late Release progress remains explicitly admitted", diagnostics);
            RequireOrdered(receiveLate, new[]
            {
                "IsAcceptedRunningGameJoinBarrierEgressPrepared(",
                "accepted.ReleaseInProgress = true;",
                "bool releaseSent = SendRunningGameJoinBarrier(accepted,\n                WorldEntryBarrierPhase.Release, reliableFallback: true);",
                "accepted.ReleaseInProgress = false;",
                "if (releaseSent && IsAcceptedRunningGameJoinCurrent(accepted) &&",
                "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "CompleteAcceptedRunningGameJoinReleaseIfCurrent("
            }, "late Prepared admission, retryable Release continuation, and guarded membership publication", diagnostics);

            // The running-join pair judges the report it parses: after the accepted-join
            // guards, before the newcomer notice is confirmed and before any Release. A
            // report that is not judged, or that does not match, drops exactly the judged
            // join; the judged join is rechecked by identity after the judge can run callbacks.
            Require(transport, "partial void JudgeRunningJoinInstalledReceipt(WorldEntryLoadAttempt attempt,",
                "running-join receipt judge hook", diagnostics);
            RequireOrdered(receiveLate, new[]
            {
                "!IsAcceptedRunningGameJoinCurrent(accepted)",
                "JudgeRunningJoinInstalledReceipt(accepted.Attempt, sender.m_SteamID, installed,",
                "if (!IsExactAcceptedRunningGameJoin(accepted, session)) return true;",
                "if (!judged || !string.IsNullOrEmpty(refusal))",
                "RefuseRunningJoinReceipt(accepted, session, sender.m_SteamID,",
                "accepted.InstalledReceipt = installed;",
                "ConfirmRunningJoinNewcomerPublication(sender.m_SteamID, installed);",
                "accepted.ReleaseInProgress = true;"
            }, "late Prepared receipt judged before the newcomer confirmation and the Release", diagnostics);
            string refuseLate = MethodBody(runningJoin, "private void RefuseRunningJoinReceipt(");
            RequireOrdered(refuseLate, new[]
            {
                "IsExactAcceptedRunningGameJoin(accepted, session)",
                "acceptedRunningGameJoins.Remove(joiner);",
                "CoopMod.Logger.LogWarning(",
                "RetireRunningJoinAttemptRecords(attempt);",
                "AnnounceRunningJoinReceiptRefused(joiner);"
            }, "refused late Prepared receipt removes the exact accepted join before it logs", diagnostics);
            string sendLate = MethodBody(runningJoin, "private bool SendRunningGameJoinBarrier(");
            Require(sendLate, "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                "late Prepare/Release schema preflight", diagnostics);
            Require(sendLate, "return SendRunningGameJoinPrepare(accepted, message);",
                "late Prepare Barrier continuation", diagnostics);
            RequireOrdered(sendLate, new[]
            {
                "for (int i = 0; i < 3; i++)",
                "!IsCurrentLobbyMember(peer)",
                "!lobby.IsPeerCompatibilityValidated(peer)",
                "!IsAcceptedRunningGameJoinCurrent(accepted)",
                "!IsAcceptedRunningGameJoinBarrierProofCurrent(",
                "SendBinaryImmediate(peer, (byte[])message.Clone(),",
                "if (!IsAcceptedRunningGameJoinBarrierProofCurrent("
            }, "late Release native authentication and passive proofs at each direct handoff", diagnostics);
            RequireOrdered(sendLate, new[]
            {
                "if (reliableFallback && lobby != null",
                "lobby.IsPeerCompatibilityValidated(peer)",
                "IsAcceptedRunningGameJoinCurrent(accepted)",
                "reliable.TryQueueGuardedBatch(new[] { peer }, message, 0, () =>",
                "IsAcceptedRunningGameJoinBarrierProofCurrent("
            }, "late Release callback preflight before guarded reliable admission", diagnostics);
            string handoff = MethodBody(runningJoin,
                "private void TryQueueAcceptedRunningGameJoinHandoff(");
            RequireOrdered(handoff, new[]
            {
                "if (accepted == null || accepted.HandoffInProgress) return;",
                "accepted.HandoffInProgress = true;",
                "TryQueueAcceptedRunningGameJoinHandoffReserved(accepted);",
                "finally",
                "accepted.HandoffInProgress = false;"
            }, "host tick reserves the exact accepted row before any callback-capable proof", diagnostics);
            string handoffCore = MethodBody(runningJoin,
                "private void TryQueueAcceptedRunningGameJoinHandoffReserved(");
            RequireOrdered(handoffCore, new[]
            {
                "if (!accepted.HostReadyQueued &&",
                "!SendRunningGameJoinHostReady(accepted)",
                "if (!accepted.HostReadyQueued || accepted.PrepareSent",
                "SendRunningGameJoinBarrier(accepted, WorldEntryBarrierPhase.Prepare);"
            }, "late host Ready is admitted before its pair Prepare", diagnostics);
            string hostReady = MethodBody(runningJoin,
                "private bool SendRunningGameJoinHostReady(");
            Require(hostReady, "WorldEntryLoadCodec.WriteReady(accepted.Attempt)",
                "late host Ready frames the exact accepted pair", diagnostics);
            Require(hostReady,
                "reliable.TryQueueGuardedBatch(new[] { peer }, message, 0, () =>",
                "late host Ready uses guarded reliable lane-zero admission", diagnostics);
            Require(hostReady, "IsAcceptedRunningGameJoinReadyHandoffProofCurrent(",
                "late host Ready authenticates its exact current scope", diagnostics);
            RequireAbsent(hostReady, "SendBinaryImmediate(",
                "late host Ready has no immediate transport bypass", diagnostics);
            string prepare = MethodBody(runningJoin,
                "private bool SendRunningGameJoinPrepare(");
            RequireOrdered(prepare, new[]
            {
                "accepted.PrepareQueueInProgress = true;",
                "accepted.PrepareQueueAttempts++;",
                "accepted.NextPrepareQueueAt = Time.realtimeSinceStartup +",
                "reliable.TryQueueGuardedBatch(new[] { peer }, message, 0, () =>",
                "finally",
                "accepted.PrepareQueueInProgress = false;",
                "if (!queued || !IsAcceptedRunningGameJoinPrepareProofCurrent(",
                "accepted.PrepareSent = true;"
            }, "late Prepare paced guarded lane-zero queue and post-callback currentness", diagnostics);
            Require(prepare, "accepted.HostReadyQueued",
                "late Prepare requires the host's earlier Ready", diagnostics);
            Require(prepare, "RunningJoinBarrierQueueRetrySeconds",
                "late Prepare retries remain paced", diagnostics);
            RequireAbsent(prepare, "MaxRunningJoinBarrierQueueAttempts",
                "late Prepare remains retryable through the accepted deadline", diagnostics);
            RequireAbsent(prepare, "SendBinaryImmediate(",
                "late Prepare has no immediate or unreliable bypass", diagnostics);
            string handoffProof = MethodBody(runningJoin,
                "private bool IsAcceptedRunningGameJoinReadyHandoffProofCurrent(");
            Require(handoffProof, "ActorOperationSession.TryGetCurrent(",
                "late Ready and Prepare current actor-session binding", diagnostics);
            Require(handoffProof, "ActorOperationSession.TryGetLocalBinding(",
                "late Ready and Prepare retained actor-session lifetime", diagnostics);
            Require(handoffProof, "Time.realtimeSinceStartup >= accepted.ExpiresAt",
                "late Ready and Prepare accepted expiry veto", diagnostics);
            Require(handoffProof, "IsCurrentLobbyMember(peer)",
                "late Ready and Prepare current lobby membership", diagnostics);
            Require(handoffProof, "IsAcceptedRunningJoinHostSaveCurrent(accepted)",
                "late Ready and Prepare exact live host campaign", diagnostics);
            Require(handoffProof, "IsAcceptedRunningGameJoinCurrent(accepted)",
                "late Ready and Prepare post-callback full pair revalidation", diagnostics);
            Require(handoffProof, "!accepted.HostReadyQueued ||",
                "late Prepare host Ready ordering proof", diagnostics);
            string releaseProof = MethodBody(runningJoin,
                "private bool IsAcceptedRunningGameJoinBarrierProofCurrent(");
            Require(releaseProof, "ActorOperationSession.TryGetCurrent(",
                "late Release current actor-session binding", diagnostics);
            Require(releaseProof, "ActorOperationSession.TryGetLocalBinding(",
                "late Release retained actor-session lifetime", diagnostics);
            Require(releaseProof, "Time.realtimeSinceStartup >= accepted.ExpiresAt",
                "late Release accepted expiry veto", diagnostics);
            Require(releaseProof, "IsPeerReleased(peer)",
                "late Release peer-release veto", diagnostics);
            string releasePreflight = MethodBody(runningJoin,
                "private bool IsAcceptedRunningGameJoinBarrierEgressPrepared(");
            Require(releasePreflight, "IsCurrentLobbyMember(peer)",
                "late Release active target membership preflight", diagnostics);
            Require(releasePreflight, "lobby.IsPeerCompatibilityValidated(peer)",
                "late Release callback-capable compatibility preflight", diagnostics);
            string completeRelease = MethodBody(runningJoin,
                "private void CompleteAcceptedRunningGameJoinReleaseIfCurrent(");
            RequireOrdered(completeRelease, new[]
            {
                "IsAcceptedRunningGameJoinCurrent(accepted)",
                "IsAcceptedRunningGameJoinBarrierProofCurrent(",
                "worldPresentationMembership.AddAcceptedWorldPeer(",
                "IsAcceptedRunningGameJoinCurrent(accepted)",
                "IsAcceptedRunningGameJoinBarrierProofCurrent(",
                "BroadcastWorldParticipantRoster()"
            }, "late Release actor reauthentication before membership and roster publication", diagnostics);
            Require(receiveLate, "IsAcceptedRunningGameJoinBarrierEgressPrepared(",
                "late Release callback checks precede progress publication", diagnostics);
            Require(receiveLate, "accepted.ReleaseInProgress = true;",
                "late Release protects retries from reentrant Prepared frames", diagnostics);
            Require(receiveLate, "if (releaseSent && IsAcceptedRunningGameJoinCurrent(accepted) &&",
                "late Release native actor reauthentication precedes membership publication", diagnostics);
            return diagnostics.ToArray();
        }

        private static string Read(Func<string, string> readSource, string file, string role,
            List<StateFieldDiagnostic> diagnostics)
        {
            string source = readSource(file);
            if (source == null) diagnostics.Add(Missing(file, "the " + role + " source file is missing"));
            return source;
        }

        private static string MethodBody(string source, string marker)
        {
            int start = source.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) return string.Empty;
            int open = source.IndexOf('{', start);
            if (open < 0) return string.Empty;
            int depth = 0;
            for (int i = open; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}' && --depth == 0)
                    return source.Substring(start, i - start + 1);
            }
            return string.Empty;
        }

        private static void Require(string source, string token, string role,
            List<StateFieldDiagnostic> diagnostics)
        {
            if (source.IndexOf(token, StringComparison.Ordinal) < 0)
                diagnostics.Add(Diagnostic(StateFieldManifest.WorldEntryBarrierFramePayloadId,
                    role, "the pinned " + role + " token is missing"));
        }

        private static void RequireAbsent(string source, string token, string role,
            List<StateFieldDiagnostic> diagnostics)
        {
            if (source.IndexOf(token, StringComparison.Ordinal) >= 0)
                diagnostics.Add(Diagnostic(StateFieldManifest.WorldEntryBarrierFramePayloadId,
                    role, "the pinned " + role + " path reappeared"));
        }

        private static void RequireOrdered(string source, string[] tokens, string role,
            List<StateFieldDiagnostic> diagnostics)
        {
            int cursor = 0;
            foreach (string token in tokens)
            {
                int found = source.IndexOf(token, cursor, StringComparison.Ordinal);
                if (found < 0)
                {
                    diagnostics.Add(Diagnostic(StateFieldManifest.WorldEntryBarrierFramePayloadId,
                        role, "the pinned order for " + role + " changed at " + token));
                    return;
                }
                cursor = found + token.Length;
            }
        }

        private static StateFieldDiagnostic Missing(string file, string reason) =>
            Diagnostic(StateFieldManifest.WorldEntryBarrierFramePayloadId, file, reason);

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string reason) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.UnresolvedAnchor,
                payload, field, reason);
    }
}
