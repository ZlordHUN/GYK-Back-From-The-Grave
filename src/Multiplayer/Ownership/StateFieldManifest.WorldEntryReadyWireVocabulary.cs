using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent scalar vocabulary for the existing ReadyToPlay v1 frame.
    /// The frame has an opcode, a version, and five uint64 identities; it has
    /// no CLR DTO and grants no authority without the transport's sender,
    /// session, accepted-attempt, and frozen-target checks.
    /// </summary>
    internal static class WorldEntryReadyWireProtocolVocabulary
    {
        private const string CodecFile = "Multiplayer/Session/WorldEntryLoadCodec.cs";
        private const string MessageOpFile = "Network/Protocol/MessageOp.cs";
        private const string TransportFile = "Network/Steam/SteamP2PManager.WorldEntry.cs";
        private const string RunningJoinFile = "Network/Steam/SteamP2PManager.RunningGameJoin.cs";
        private const string HostAdmissionFile = "Network/Steam/SteamP2PManager.HostSaveAdmission.cs";
        private static readonly string[] Fields =
        {
            "Opcode", "Version", "LobbyId", "HostSteamId", "SessionEpoch", "WorldGenerationId", "LoadId"
        };

        internal static bool IsPayload(string payloadId) => string.Equals(
            payloadId?.Trim(), StateFieldManifest.WorldEntryReadyFramePayloadId,
            StringComparison.OrdinalIgnoreCase);

        internal static bool IsExactLogicalField(string payloadId, string fieldName)
        {
            if (!IsPayload(payloadId)) return false;
            for (int i = 0; i < Fields.Length; i++)
                if (string.Equals(Fields[i], fieldName, StringComparison.Ordinal)) return true;
            return false;
        }

        internal static bool EnsureCoverage() =>
            StateFieldManifest.Validate(StateFieldManifest.WorldEntryReadyFramePayloadId).Length == 0;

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
                            "a ReadyToPlay scalar is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }

            foreach (string field in Fields)
            {
                if (!actual.TryGetValue(field, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, field, "the pinned ReadyToPlay frame requires this scalar"));
                    continue;
                }

                string expectedCapture = field == "Opcode" ? "Op.ReadyToPlay" :
                    field == "Version" ? "Version" : "attempt." + field;
                string expectedCodec = field == "Opcode" ?
                    "new MsgWriter(Op.ReadyToPlay, ReadyBytes)" :
                    field == "Version" ? "writer.Write(Version);" :
                    "writer.Write(attempt." + field + ");";
                if (rule.Ownership != StateOwnershipKind.SessionRuntime ||
                    rule.Lane != StateFieldLane.Envelope ||
                    rule.Disposition != StateFieldDisposition.ConsumeAsFraming ||
                    !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.WorldEntryReadyWireField ||
                    !string.Equals(rule.AnchorName, field, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, expectedCapture, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, expectedCodec, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, CodecFile, StringComparison.Ordinal) ||
                    !string.IsNullOrEmpty(rule.InstallToken) ||
                    !string.IsNullOrEmpty(rule.InstallFile) ||
                    !string.IsNullOrEmpty(rule.SerializationCondition))
                    diagnostics.Add(Diagnostic(payloadId, field,
                        "the ReadyToPlay scalar owner, framing disposition, source roles, or exact anchor changed"));
                actual.Remove(field);
            }

            foreach (var unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "the scalar is outside the frozen ReadyToPlay v1 frame"));
            return diagnostics.ToArray();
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

            string codec = Read(readSource, CodecFile, "ReadyToPlay codec", diagnostics);
            string ops = Read(readSource, MessageOpFile, "application opcode", diagnostics);
            string transport = Read(readSource, TransportFile, "initial transport", diagnostics);
            string runningJoin = Read(readSource, RunningJoinFile, "running-join Ready continuation", diagnostics);
            string hostAdmission = Read(readSource, HostAdmissionFile,
                "accepted running-join row currentness", diagnostics);
            if (codec == null || ops == null || transport == null || runningJoin == null ||
                hostAdmission == null)
                return diagnostics.ToArray();

            string writeReady = MethodBody(codec, "public static byte[] WriteReady(");
            Require(writeReady,
                "if (attempt == null || !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||\n                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return null;",
                "Ready writer schema guard", diagnostics);
            Require(writeReady, "new MsgWriter(Op.ReadyToPlay, ReadyBytes)", "Ready opcode writer", diagnostics);
            Require(writeReady, "WriteHeader(writer, attempt);", "Ready shared-header writer", diagnostics);
            Require(codec, "public const byte Version = 1;", "fixed v1 version", diagnostics);
            Require(codec, "public const int CommonHeaderBytes = 42;", "42-byte common header", diagnostics);
            Require(codec, "public const int ReadyBytes = CommonHeaderBytes;", "fixed Ready frame size", diagnostics);
            Require(ops, "ReadyToPlay = 6", "ReadyToPlay application opcode", diagnostics);

            string writeHeader = MethodBody(codec, "private static void WriteHeader(");
            RequireOrdered(writeHeader, new[]
            {
                "writer.Write(Version);", "writer.Write(attempt.LobbyId);",
                "writer.Write(attempt.HostSteamId);", "writer.Write(attempt.SessionEpoch);",
                "writer.Write(attempt.WorldGenerationId);",
                "writer.Write(attempt.LoadId);"
            }, "Ready header scalar order", diagnostics);

            string tryReadReady = MethodBody(codec, "public static bool TryReadReady(");
            Require(tryReadReady,
                "if (expectedAttempt == null || !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||\n                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return false;",
                "Ready reader schema guard", diagnostics);
            Require(tryReadReady, "reader.Op == Op.ReadyToPlay", "Ready reader opcode", diagnostics);
            Require(tryReadReady, "reader.Length == ReadyBytes", "Ready reader exact size", diagnostics);
            Require(tryReadReady, "TryReadMatchingHeader(ref reader, expectedAttempt)", "Ready reader exact identities", diagnostics);
            Require(tryReadReady,
                "return matches && WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() &&\n                    WorldEntryLoadAttempt.EnsureRecordTypeCoverage();",
                "Ready reader final schema check", diagnostics);

            string tryReadHeader = MethodBody(codec, "private static bool TryReadHeader(");
            RequireOrdered(tryReadHeader, new[]
            {
                "reader.ReadByte() != Version", "lobby = reader.ReadUInt64();",
                "host = reader.ReadUInt64();", "epoch = reader.ReadUInt64();",
                "generation = reader.ReadUInt64();",
                "load = reader.ReadUInt64();"
            }, "Ready reader scalar order", diagnostics);
            string match = MethodBody(codec, "private static bool TryReadMatchingHeader(");
            RequireOrdered(match, new[]
            {
                "lobby == expected.LobbyId", "host == expected.HostSteamId",
                "epoch == expected.SessionEpoch", "generation == expected.WorldGenerationId",
                "load == expected.LoadId"
            }, "Ready expected-attempt comparison", diagnostics);

            string broadcast = MethodBody(transport, "public void BroadcastReadyToPlay(");
            Require(broadcast, "WorldEntryReadyWireProtocolVocabulary.EnsureCoverage()",
                "Ready broadcast preflight", diagnostics);
            Require(broadcast, "SendWorldEntryToRoster(attempt, message,", "Ready frozen-roster handoff", diagnostics);
            string sendRoster = MethodBody(transport, "private void SendWorldEntryToRoster(");
            Require(sendRoster, "if (requireReadyFrame && (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||",
                "Ready roster send guard", diagnostics);
            Require(sendRoster,
                "reliable.TryQueueGuardedBatch(recipients, message, 0, () =>",
                "Ready guarded reliable queue admission", diagnostics);
            Require(sendRoster,
                "IsWorldEntryReadyQueueProofCurrent(",
                "Ready passive pre-admission proof", diagnostics);
            string readyQueueProof = MethodBody(transport,
                "private bool IsWorldEntryReadyQueueProofCurrent(");
            Require(readyQueueProof, "ActorOperationSession.TryGetCurrent(",
                "Ready current actor-session proof", diagnostics);
            Require(readyQueueProof, "ActorOperationSession.TryGetLocalBinding(",
                "Ready retained actor-session lifetime proof", diagnostics);
            Require(readyQueueProof, "SameWorldEntrySession(session, currentSession)",
                "Ready exact current actor-session identity", diagnostics);
            Require(readyQueueProof, "IsPeerReleased(new CSteamID(member))",
                "Ready release-ledger veto", diagnostics);
            string receive = MethodBody(transport, "private void HandleWorldEntryReady(");
            Require(receive, "WorldEntryReadyWireProtocolVocabulary.EnsureCoverage()",
                "Ready receive preflight and continuation", diagnostics);
            Require(receive, "IsWorldEntryPeerCurrent(senderID, attempt)",
                "Ready authenticated current-peer target", diagnostics);

            string lateReady = MethodBody(runningJoin, "internal bool TryHandleRunningGameJoinReady(");
            Require(lateReady, "accepted.Peer != sender", "late Ready exact authenticated sender", diagnostics);
            Require(lateReady, "ReferenceEquals(accepted.Session, session)", "late Ready exact active session", diagnostics);
            Require(lateReady, "!accepted.Attempt.Contains(sender.m_SteamID)", "late Ready frozen target membership", diagnostics);
            Require(lateReady, "RunningJoinAttemptTimeoutSeconds",
                "late Ready extends only the existing phase deadline", diagnostics);
            RequireOrdered(lateReady, new[]
            {
                "if (accepted.HandoffInProgress) return true;",
                "accepted.HandoffInProgress = true;",
                "IsAcceptedRunningGameJoinCurrent(accepted)",
                "if (!accepted.ReadyReceived)",
                "accepted.ReadyReceived = true;",
                "accepted.ExpiresAt = Time.realtimeSinceStartup +",
                "TryQueueAcceptedRunningGameJoinHandoffReserved(accepted);",
                "finally",
                "accepted.HandoffInProgress = false;"
            }, "late Ready reserves before proof and owns state publication", diagnostics);
            string handoff = MethodBody(runningJoin,
                "private void TryQueueAcceptedRunningGameJoinHandoff(");
            RequireOrdered(handoff, new[]
            {
                "if (accepted == null || accepted.HandoffInProgress) return;",
                "accepted.HandoffInProgress = true;",
                "TryQueueAcceptedRunningGameJoinHandoffReserved(accepted);",
                "finally",
                "accepted.HandoffInProgress = false;"
            }, "host tick reserves before handoff preflight and retains ownership through publication", diagnostics);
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
                "late host Ready frames the accepted pair", diagnostics);
            Require(hostReady,
                "reliable.TryQueueGuardedBatch(new[] { peer }, message, 0, () =>",
                "late host Ready guarded lane-zero admission", diagnostics);
            Require(hostReady, "IsAcceptedRunningGameJoinReadyHandoffProofCurrent(",
                "late host Ready exact captured scope proof", diagnostics);
            RequireOrdered(hostReady, new[]
            {
                "accepted.HostReadyQueueInProgress = true;",
                "accepted.HostReadyQueueAttempts++;",
                "accepted.NextHostReadyQueueAt = Time.realtimeSinceStartup +",
                "reliable.TryQueueGuardedBatch(new[] { peer }, message, 0, () =>",
                "finally",
                "accepted.HostReadyQueueInProgress = false;",
                "if (!queued ||",
                "accepted.HostReadyQueued = true;"
            }, "late host Ready paced guarded queue and post-callback currentness", diagnostics);
            Require(hostReady, "RunningJoinBarrierQueueRetrySeconds",
                "late host Ready retry remains paced", diagnostics);
            RequireAbsent(hostReady, "MaxRunningJoinBarrierQueueAttempts",
                "late host Ready remains retryable through accepted expiry", diagnostics);
            RequireAbsent(hostReady, "SendBinaryImmediate(",
                "late host Ready has no immediate transport bypass", diagnostics);
            string prepareSender = MethodBody(runningJoin, "private bool SendRunningGameJoinBarrier(");
            Require(prepareSender,
                "if (phase == WorldEntryBarrierPhase.Prepare &&\n                !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage()) return false;",
                "late Prepare preflight after accepted-pair validation", diagnostics);
            Require(prepareSender,
                "return SendRunningGameJoinPrepare(accepted, message);",
                "late Prepare authenticated transport handoff", diagnostics);
            string prepare = MethodBody(runningJoin,
                "private bool SendRunningGameJoinPrepare(");
            Require(prepare, "accepted.HostReadyQueued",
                "late Prepare requires the earlier host Ready", diagnostics);
            Require(prepare,
                "reliable.TryQueueGuardedBatch(new[] { peer }, message, 0, () =>",
                "late Prepare guarded lane-zero admission", diagnostics);
            Require(prepare, "IsAcceptedRunningGameJoinPrepareProofCurrent(",
                "late Prepare exact captured peer proof", diagnostics);
            Require(prepare, "accepted.NextPrepareQueueAt = Time.realtimeSinceStartup +",
                "late Prepare paced retry deadline", diagnostics);
            Require(prepare, "RunningJoinBarrierQueueRetrySeconds",
                "late Prepare retry remains paced", diagnostics);
            RequireAbsent(prepare, "MaxRunningJoinBarrierQueueAttempts",
                "late Prepare remains retryable through accepted expiry", diagnostics);
            Require(prepare, "accepted.PrepareSent = true;",
                "late Prepare records only a current admitted queue", diagnostics);
            RequireAbsent(prepare, "SendBinaryImmediate(",
                "late Prepare has no immediate transport bypass", diagnostics);
            string prepareProof = MethodBody(runningJoin,
                "private bool IsAcceptedRunningGameJoinReadyHandoffProofCurrent(");
            Require(prepareProof, "ActorOperationSession.TryGetCurrent(",
                "late Ready and Prepare current actor-session proof", diagnostics);
            Require(prepareProof, "ActorOperationSession.TryGetLocalBinding(",
                "late Ready and Prepare retained actor-session lifetime proof", diagnostics);
            Require(prepareProof, "Time.realtimeSinceStartup >= accepted.ExpiresAt",
                "late Ready and Prepare accepted expiry veto", diagnostics);
            Require(prepareProof, "IsPeerReleased(peer)",
                "late Ready and Prepare release-ledger veto", diagnostics);
            Require(prepareProof, "IsCurrentLobbyMember(peer)",
                "late Ready and Prepare active membership proof", diagnostics);
            Require(prepareProof, "IsAcceptedRunningJoinHostSaveCurrent(accepted)",
                "late Ready and Prepare frozen live host campaign proof", diagnostics);
            Require(prepareProof, "IsAcceptedRunningGameJoinCurrent(accepted)",
                "late Ready and Prepare post-callback full pair revalidation", diagnostics);
            Require(prepareProof,
                "IsAcceptedRunningJoinHostSaveCurrent(accepted) &&\n                Time.realtimeSinceStartup < accepted.ExpiresAt;",
                "late Ready and Prepare deadline is rechecked after final owner/member callbacks", diagnostics);
            string acceptedCurrent = MethodBody(hostAdmission,
                "private bool IsAcceptedRunningGameJoinCurrent(");
            Require(acceptedCurrent,
                "IsAcceptedRunningJoinHostSaveCurrent(accepted) &&\n                Time.realtimeSinceStartup < accepted.ExpiresAt;",
                "accepted-pair currentness rechecks deadline after callback-capable owner/member queries", diagnostics);
            string joinTick = MethodBody(runningJoin,
                "private void TickRunningGameJoins()");
            RequireOrdered(joinTick, new[]
            {
                "if (now >= accepted.ExpiresAt)",
                "if (accepted.HandoffInProgress) continue;",
                "TryQueueAcceptedRunningGameJoinHandoff(accepted);"
            }, "late host tick preserves terminal expiry and reserves before stage retry", diagnostics);
            RequireAbsent(joinTick, "IsAcceptedRunningGameJoinCurrent(accepted))\n                    TryQueueAcceptedRunningGameJoinHandoff(accepted)",
                "late host tick does not run an unreserved handoff preflight", diagnostics);
            Require(joinTick, "Time.realtimeSinceStartup < accepted.ExpiresAt",
                "late Ready and Prepare retry expiry cap", diagnostics);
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
                diagnostics.Add(Diagnostic(StateFieldManifest.WorldEntryReadyFramePayloadId,
                    role, "the pinned " + role + " token is missing"));
        }

        private static void RequireAbsent(string source, string token, string role,
            List<StateFieldDiagnostic> diagnostics)
        {
            if (source.IndexOf(token, StringComparison.Ordinal) >= 0)
                diagnostics.Add(Diagnostic(StateFieldManifest.WorldEntryReadyFramePayloadId,
                    role, "the pinned " + role + " path reappeared"));
        }

        private static void RequireOrdered(string source, string[] tokens, string role,
            List<StateFieldDiagnostic> diagnostics)
        {
            int previous = -1;
            for (int i = 0; i < tokens.Length; i++)
            {
                int current = source.IndexOf(tokens[i], StringComparison.Ordinal);
                if (current <= previous)
                {
                    diagnostics.Add(Diagnostic(StateFieldManifest.WorldEntryReadyFramePayloadId,
                        role, "the pinned token order changed at '" + tokens[i] + "'"));
                    return;
                }
                previous = current;
            }
        }

        private static void RequireCount(string source, string token, int minimum, string role,
            List<StateFieldDiagnostic> diagnostics)
        {
            int count = 0;
            int offset = 0;
            while ((offset = source.IndexOf(token, offset, StringComparison.Ordinal)) >= 0)
            {
                count++;
                offset += token.Length;
            }
            if (count < minimum)
                diagnostics.Add(Diagnostic(StateFieldManifest.WorldEntryReadyFramePayloadId,
                    role, "the pinned role needs at least " + minimum + " independent checks"));
        }

        private static StateFieldDiagnostic Missing(string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceFileMissing,
                StateFieldManifest.WorldEntryReadyFramePayloadId, field, message);

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                payload, field, message);
    }
}
