using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent scalar map for the existing RunningGameJoinRequest v1
    /// frame. The wire shape is seven scalars (opcode, version and five
    /// identities) in 42 bytes; authentication and admission remain in the
    /// transport and no request DTO is implied.
    /// </summary>
    internal static class RunningGameJoinRequestWireProtocolVocabulary
    {
        private const string CodecFile = "Network/Steam/RunningGameJoinCodec.cs";
        private const string MessageOpFile = "Network/Protocol/MessageOp.cs";
        private const string TransportFile = "Network/Steam/SteamP2PManager.RunningGameJoin.cs";
        private const string HostAdmissionFile = "Network/Steam/SteamP2PManager.HostSaveAdmission.cs";
        private const string HostActivationFile = "Network/Session/OnlineCoopManager.NativeStartupHostActivation.cs";
        private static readonly string[] Fields =
        {
            "Opcode", "Version", "LobbyId", "HostSteamId", "SessionEpoch", "RequestId", "ActorSteamId"
        };

        internal static bool IsPayload(string payloadId) => string.Equals(
            payloadId?.Trim(), StateFieldManifest.RunningGameJoinRequestFramePayloadId,
            StringComparison.OrdinalIgnoreCase);

        internal static bool IsExactLogicalField(string payloadId, string fieldName)
        {
            if (!IsPayload(payloadId)) return false;
            for (int i = 0; i < Fields.Length; i++)
                if (string.Equals(Fields[i], fieldName, StringComparison.Ordinal)) return true;
            return false;
        }

        internal static bool EnsureCoverage() => StateFieldManifest.Validate(
            StateFieldManifest.RunningGameJoinRequestFramePayloadId).Length == 0;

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
                            "a RunningGameJoinRequest scalar is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }

            foreach (string field in Fields)
            {
                if (!actual.TryGetValue(field, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, field, "the pinned RunningGameJoinRequest v1 frame requires this scalar"));
                    continue;
                }

                string expectedCapture = field == "Opcode" ? "Op.RunningGameJoinRequest" :
                    field == "Version" ? "Version" :
                    field == "RequestId" ? "requestId" : "binding." +
                    (field == "LobbyId" ? "LobbyId" :
                     field == "HostSteamId" ? "HostSteamId" :
                     field == "SessionEpoch" ? "Epoch" : "LocalActorSteamId");
                string expectedCodec = field == "Opcode" ?
                    "new MsgWriter(Op.RunningGameJoinRequest, RequestBytes)" :
                    field == "Version" ? "writer.Write(Version);" :
                    field == "LobbyId" ? "writer.Write(lobbyId);" :
                    field == "HostSteamId" ? "writer.Write(hostSteamId);" :
                    field == "SessionEpoch" ? "writer.Write(epoch);" :
                    field == "RequestId" ? "writer.Write(requestId);" :
                    "writer.Write(actorSteamId);";
                if (rule.Ownership != StateOwnershipKind.SessionRuntime ||
                    rule.Lane != StateFieldLane.Envelope ||
                    rule.Disposition != StateFieldDisposition.ConsumeAsFraming ||
                    !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.RunningGameJoinRequestWireField ||
                    !string.Equals(rule.AnchorName, field, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, expectedCapture, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, expectedCodec, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, CodecFile, StringComparison.Ordinal) ||
                    !string.IsNullOrEmpty(rule.InstallToken) ||
                    !string.IsNullOrEmpty(rule.InstallFile) ||
                    !string.IsNullOrEmpty(rule.SerializationCondition))
                    diagnostics.Add(Diagnostic(payloadId, field,
                        "the request scalar owner, framing disposition, source roles, or exact anchor changed"));
                actual.Remove(field);
            }
            foreach (var unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "the scalar is outside the frozen RunningGameJoinRequest v1 frame"));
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

            string codec = Read(readSource, CodecFile, "request codec", diagnostics);
            string ops = Read(readSource, MessageOpFile, "application opcode", diagnostics);
            string transport = Read(readSource, TransportFile, "request transport", diagnostics);
            string hostAdmission = Read(readSource, HostAdmissionFile,
                "host save-request admission", diagnostics);
            string hostActivation = Read(readSource, HostActivationFile,
                "host running-join activation", diagnostics);
            if (codec == null || ops == null || transport == null ||
                hostAdmission == null || hostActivation == null) return diagnostics.ToArray();

            Require(codec, "internal const int RequestBytes = IdentityBytes;",
                "fixed 42-byte request size", diagnostics);
            Require(codec, "internal const int IdentityBytes = 1 + 1 + 5 * sizeof(ulong);",
                "seven request scalars including opcode and version", diagnostics);
            Require(codec, "internal const byte Version = 1;", "protocol version one", diagnostics);
            Require(ops, "RunningGameJoinRequest = 120", "RunningGameJoinRequest opcode", diagnostics);

            string writer = MethodBody(codec, "internal static byte[] WriteRequest(");
            RequireOrdered(writer, new[]
            {
                "if (!EnsureRequestFieldCoverage() ||", "new MsgWriter(Op.RunningGameJoinRequest, RequestBytes)",
                "WriteIdentity(writer, binding.LobbyId, binding.HostSteamId,",
                "binding.Epoch, requestId, binding.LocalActorSteamId)"
            }, "request writer schema gate and exact scalar source order", diagnostics);
            string identityWriter = MethodBody(codec, "private static void WriteIdentity(");
            RequireOrdered(identityWriter, new[]
            {
                "writer.Write(Version);", "writer.Write(lobbyId);", "writer.Write(hostSteamId);",
                "writer.Write(epoch);", "writer.Write(requestId);", "writer.Write(actorSteamId);"
            }, "request shared scalar writer order", diagnostics);

            string reader = MethodBody(codec, "internal static bool TryReadRequest(");
            RequireOrdered(reader, new[]
            {
                "if (!EnsureRequestFieldCoverage() ||", "reader.Op != Op.RunningGameJoinRequest",
                "reader.Length != RequestBytes", "reader.ReadByte() != Version",
                "ulong readLobbyId = reader.ReadUInt64();", "ulong readHostSteamId = reader.ReadUInt64();",
                "ulong readEpoch = reader.ReadUInt64();", "ulong readRequestId = reader.ReadUInt64();",
                "ulong readActorSteamId = reader.ReadUInt64();", "!EnsureRequestFieldCoverage()",
                "lobbyId = readLobbyId;", "actorSteamId = readActorSteamId;"
            }, "request reader exact order and no output publication before final schema proof", diagnostics);

            string client = MethodBody(transport, "internal bool RequestRunningGameJoin()");
            RequireOrdered(client, new[]
            {
                "long requestGeneration = worldEntryAttemptGeneration",
                "RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage()",
                "LobbyReadySystem.IsLocalPlayerReady()",
                "IsRunningGameJoinRequestClientNativeProofCurrent(session, lobby)",
                "RunningGameJoinCodec.WriteRequest(session, requestId)",
                "session, lobby, reliable, requestGeneration, null",
                "bool admitting = true",
                "reliable.TryQueueGuardedBatch(new[] { host }, message,",
                "Multiplayer.LobbyReadySystem.READY_CHANNEL, () =>",
                "? IsRunningGameJoinRequestClientQueueProofCurrent(",
                "session, lobby, reliable, requestGeneration, null",
                ": IsRunningGameJoinRequestClientQueueProofCurrent(",
                "session, lobby, reliable, requestGeneration, pending",
                "finally",
                "admitting = false",
                "if (!queued)",
                "session, lobby, reliable, requestGeneration, null",
                "pendingRunningGameJoinRequest = pending"
            }, "client request actor/session revalidation, vacant admission, exact published pending guard and deferred queue retirement", diagnostics);
            int queueStart = client.IndexOf("reliable.TryQueueGuardedBatch(", StringComparison.Ordinal);
            int queueEnd = queueStart < 0 ? -1 :
                client.IndexOf("finally", queueStart, StringComparison.Ordinal);
            string guardedQueue = queueStart < 0 || queueEnd < 0 ? string.Empty :
                client.Substring(queueStart, queueEnd - queueStart);
            RequireOrdered(guardedQueue, new[]
            {
                "IsRunningGameJoinRequestClientQueueProofCurrent(",
                "session, lobby, reliable, requestGeneration, null",
                ": IsRunningGameJoinRequestClientQueueProofCurrent(",
                "session, lobby, reliable, requestGeneration, pending"
            }, "client guarded queue uses vacancy only during admission then requires the exact pending request", diagnostics);
            string clientNative = MethodBody(transport,
                "private bool IsRunningGameJoinRequestClientNativeProofCurrent(");
            RequireOrdered(clientNative, new[]
            {
                "ReferenceEquals(this, SteamP2PManager.Instance)",
                "SteamUser.GetSteamID()", "lobby.GetLobbyOwner()",
                "ActorOperationSession.TryGetCurrent(", "IsCurrentWorldEntrySession(session)",
                "return RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() &&",
                "ReferenceEquals(this, SteamP2PManager.Instance)",
                "ReferenceEquals(worldEntrySession, session)"
            }, "client fresh native actor/owner authentication with exact registry and manager", diagnostics);
            string clientQueue = MethodBody(transport,
                "private bool IsRunningGameJoinRequestClientQueueProofCurrent(");
            RequireOrdered(clientQueue, new[]
            {
                "RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage()",
                "ReferenceEquals(this, SteamP2PManager.Instance)",
                "ReferenceEquals(Reliable, reliable)",
                "IsRunningGameJoinRequestPendingProofCurrent(",
                "LobbyReadySystem.IsPlayerReady(",
                "ActorOperationSession.TryGetCurrent(", "SameWorldEntrySession(session, current)",
                "IsPeerReleased(new CSteamID(session.HostSteamId))",
                "bool compatible = lobby.HasCachedPeerCompatibility(host.m_SteamID)",
                "return compatible &&",
                "ReferenceEquals(this, SteamP2PManager.Instance)",
                "IsRunningGameJoinRequestPendingProofCurrent("
            }, "passive exact actor/session/manager/host/ready/compatibility proof for vacant admission or its current unexpired pending request", diagnostics);
            string clientPending = MethodBody(transport,
                "private bool IsRunningGameJoinRequestPendingProofCurrent(");
            RequireOrdered(clientPending, new[]
            {
                "expectedGeneration != worldEntryAttemptGeneration",
                "if (expectedPending == null)",
                "pendingRunningGameJoinRequest == null",
                "ReferenceEquals(pendingRunningGameJoinRequest, expectedPending)",
                "ReferenceEquals(expectedPending.Session, session)",
                "expectedPending.Host.m_SteamID == session?.HostSteamId",
                "expectedPending.RequestId != 0UL",
                "Time.realtimeSinceStartup < expectedPending.ExpiresAt"
            }, "request queue lifetime accepts vacancy only before publication and pins the exact current, unexpired pending object afterward", diagnostics);

            string host = MethodBody(transport,
                "internal void HandleRunningGameJoinRequest(CSteamID sender, ref MsgReader reader)");
            Require(host, "RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage()",
                "host request schema gate", diagnostics);
            Require(host, "RememberRunningGameJoinRequest(sender.m_SteamID, requestId)",
                "host nonce ledger admission", diagnostics);
            RequireOrdered(host, new[]
            {
                "TryReadRequest(ref reader,", "IsCurrentRunningJoinRequestSender(sender, session)",
                "RememberRunningGameJoinRequest(sender.m_SteamID, requestId)",
                "GetNewHostPeerLobbyAdmissionState()",
                "if (!IsCurrentRunningJoinRequestSender(sender, session) ||",
                "!RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage()",
                "LobbyReadySystem.IsPlayerReady(sender)",
                "if (!IsCurrentRunningJoinRequestSender(sender, session) ||",
                "!RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage()",
                "TryCaptureActiveHostSave(out MainGame hostGame,",
                "IsCurrentRunningJoinRequestSender(sender, session);",
                "RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();",
                "IsRunningGameJoinPairCurrent(attempt, session)",
                "IsCurrentRunningJoinRequestSender(sender, session);",
                "RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();",
                "acceptedRunningGameJoins[sender.m_SteamID] = accepted;",
                "bool ExactAcceptedActivationCurrent()",
                "ReferenceEquals(currentActivation, accepted)",
                "IsAcceptedRunningGameJoinCurrent(accepted)",
                "bool PrepareCampaignRecords()",
                "CampaignRecordsRuntime.PrepareForRunningGameJoin(this, session, accepted.Attempt,",
                "ExactAcceptedActivationCurrent)",
                "online?.EnableAsHostForRunningGameJoin(sender, PrepareCampaignRecords) == true",
                "PrepareCampaignRecords() && NotifyRunningPeerEnteredWorld(online, sender)",
                "bool acceptedStillOwned = acceptedRunningGameJoins.TryGetValue(",
                "bool schemaCurrent = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();",
                "bool authorityCurrent = IsCurrentRunningJoinRequestSender(sender, session);",
                "readyAfterAvatar = LobbyReadySystem.IsPlayerReady(sender);",
                "authorityCurrent &= IsCurrentRunningJoinRequestSender(sender, session);",
                "schemaCurrent &= RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();",
                "admissionAfterAvatar = GetNewHostPeerLobbyAdmissionState();",
                "authorityCurrent &= IsCurrentRunningJoinRequestSender(sender, session);",
                "schemaCurrent &= RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();",
                "authorityCurrent = IsCurrentRunningJoinRequestSender(sender, session);",
                "bool postCleanupSchema = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();",
                "exactPostCleanupLedger",
                "ForgetRunningGameJoinRequest(session, sender.m_SteamID,",
                "RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage()"
            }, "host authenticated request admission, callback rechecks, exact save, reservation and avatar continuation", diagnostics);
            string hostJoinActivation = MethodBody(hostActivation,
                "internal bool EnableAsHostForRunningGameJoin(");
            RequireOrdered(hostJoinActivation, new[]
            {
                "clientSteamID == CSteamID.Nil",
                "prepareCampaignRecordsBeforeReplication == null",
                "nativeStartupHostActivationClaim != null",
                "EnableAsHostCore(clientSteamID, null, null, null, null,",
                "prepareCampaignRecordsBeforeReplication)"
            }, "running-join host activation accepts only the restore callback and delegates it to the real host path", diagnostics);
            string hostActivationCore = MethodBody(hostActivation,
                "private bool EnableAsHostCore(");
            RequireOrdered(hostActivationCore, new[]
            {
                "if (!CampaignSaveFieldBoundary.EnsureCoverage(MainGame.me?.save))",
                "SteamIdCharacterResolver.TryResolve(clientSteamID,",
                "SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(",
                "IsHost = true;", "localPlayer = resolvedLocalPlayer;",
                "TryEnsureRemotePeerRecord(", "SpawnRemotePlayer();",
                "if (hostClient.Player == null || !hostClient.SpawnComplete)",
                "IsOnlineCoopEnabled = true;",
                "prepareCampaignRecordsBeforeReplication()",
                "EnableSecondaryRemotePeers();",
                "GameTimeSync.Instance?.EnableSync()"
            }, "successful running-join activation publishes its resolved host and spawned peer, binds campaign before secondary peers or sync", diagnostics);
            string hostSender = MethodBody(hostAdmission,
                "private bool IsCurrentRunningJoinRequestSender(");
            RequireOrdered(hostSender, new[]
            {
                "lobby.IsPeerCompatibilityValidated(sender)",
                "IsCurrentLobbyMember(sender)", "IsCurrentWorldEntrySession(session)",
                "ReferenceEquals(SteamLobbyManager.Instance, lobby)",
                "ReferenceEquals(this, SteamP2PManager.Instance)",
                "lobby.HasCompletedHostPeerAdmission(sender)",
                "lobby.HasCachedPeerCompatibility(sender.m_SteamID)",
                "!IsPeerReleased(sender)"
            }, "host final passive admission/compatibility/release proof after native queries", diagnostics);
            string nonceRollback = MethodBody(transport,
                "private bool ForgetRunningGameJoinRequest(");
            RequireOrdered(nonceRollback, new[]
            {
                "ReferenceEquals(this, SteamP2PManager.Instance)",
                "ReferenceEquals(worldEntrySession, expectedSession)",
                "ReferenceEquals(seen, expectedLedger)", "!seen.Contains(requestId)"
            }, "schema-only nonce cleanup retains exact manager/session/ledger ownership", diagnostics);
            Require(host, "ReferenceEquals(this, SteamP2PManager.Instance)",
                "host manager identity at mutation boundary", diagnostics);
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
                diagnostics.Add(Diagnostic(StateFieldManifest.RunningGameJoinRequestFramePayloadId,
                    role, "the pinned " + role + " token is missing"));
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
                    diagnostics.Add(Diagnostic(StateFieldManifest.RunningGameJoinRequestFramePayloadId,
                        role, "the pinned order for " + role + " changed at " + token));
                    return;
                }
                cursor = found + token.Length;
            }
        }

        private static StateFieldDiagnostic Missing(string file, string reason) =>
            Diagnostic(StateFieldManifest.RunningGameJoinRequestFramePayloadId, file, reason);

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string reason) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                payload, field, reason);
    }
}
