using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independently pins the mutable fishing presentation record, its v1 codec
    /// roles and the passive remote-avatar consumers. Fish identity and success
    /// are visual claims only; this boundary cannot resolve a catch or consume bait.
    /// </summary>
    internal static class FishingPresentationWireProtocolVocabulary
    {
        private const BindingFlags DeclaredMembers = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags Constructors = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const string Namespace = "GraveyardKeeperCoop.Multiplayer";
        private const string Payload = "fishing-presentation-state-record";
        private const string StateFile = "Multiplayer/Gameplay/FishingPresentationState.cs";
        private const string SyncFile = "Multiplayer/Gameplay/FishingPresentationSync.cs";
        private const string SteamFile = "Network/Steam/SteamP2PManager.cs";

        private sealed class FieldSpec
        {
            internal FieldSpec(Type type, string capture, string write, string read, string render)
            {
                Type = type;
                Capture = capture;
                Write = write;
                Read = read;
                Render = render;
            }

            internal Type Type { get; }
            internal string Capture { get; }
            internal string Write { get; }
            internal string Read { get; }
            internal string Render { get; }
            // Framing fields are stamped in Send and ordered by the receiver: the sequence and the pose stamp.
            internal bool IsFraming =>
                Capture.StartsWith("state.Sequence", StringComparison.Ordinal) ||
                Capture.StartsWith("state.PoseSequence", StringComparison.Ordinal) ||
                Capture.StartsWith("state.ActionSequence", StringComparison.Ordinal) ||
                Capture.StartsWith("state.OwnerKind", StringComparison.Ordinal);
        }

        private static readonly Dictionary<string, FieldSpec> Fields = BuildFields();

        internal static bool IsPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), Payload, StringComparison.OrdinalIgnoreCase);

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            IsPayload(payloadId) && fieldName != null && Fields.ContainsKey(fieldName);

        internal static bool EnsureRecordTypeCoverage(Type recordType) =>
            StateFieldRecordGuard.EnsureCoverage(Payload, recordType);

        internal static string[] GetExpectedPhysicalFields()
        {
            var names = new List<string>(Fields.Keys);
            names.Sort(StringComparer.Ordinal);
            return names.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();

            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
            {
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(rule.FieldName, "the fishing presentation field is classified more than once"));
                    else
                        actual.Add(rule.FieldName, rule);
                }
            }

            foreach (var expected in Fields)
            {
                if (!actual.TryGetValue(expected.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        Payload, expected.Key, "the exact fishing presentation field is required"));
                    continue;
                }

                FieldSpec spec = expected.Value;
                bool sequence = spec.IsFraming;
                StateFieldLane lane = sequence ? StateFieldLane.Envelope : StateFieldLane.SenderSessionRuntime;
                StateFieldDisposition disposition = sequence
                    ? StateFieldDisposition.ConsumeAsFraming
                    : StateFieldDisposition.InstallSenderSession;
                string install = sequence ? string.Empty : "remote.State = state;";
                bool matches = rule.Ownership == StateOwnershipKind.SessionRuntime &&
                    rule.Lane == lane && rule.Disposition == disposition && rule.Serialized &&
                    rule.AnchorKind == StateFieldAnchor.FishingPresentationWireField &&
                    string.Equals(rule.AnchorName, expected.Key, StringComparison.Ordinal) &&
                    string.Equals(rule.CaptureToken, spec.Capture, StringComparison.Ordinal) &&
                    string.Equals(rule.CodecToken, spec.Write, StringComparison.Ordinal) &&
                    string.Equals(rule.InstallToken, install, StringComparison.Ordinal) &&
                    string.Equals(rule.CaptureFile, SyncFile, StringComparison.Ordinal) &&
                    string.Equals(rule.CodecFile, StateFile, StringComparison.Ordinal) &&
                    string.Equals(rule.InstallFile, sequence ? string.Empty : SyncFile, StringComparison.Ordinal) &&
                    string.Equals(rule.SerializationCondition, "Always", StringComparison.Ordinal);
                if (!matches)
                    diagnostics.Add(Diagnostic(expected.Key,
                        "owner, session lane, disposition, serialization, anchor or exact role site changed"));
                actual.Remove(expected.Key);
            }

            foreach (var unexpected in actual)
                diagnostics.Add(Diagnostic(unexpected.Key, "field is outside the pinned fishing presentation shape"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    Payload, string.Empty, "the fishing presentation record type is unavailable"));
                return diagnostics.ToArray();
            }

            if (recordType.Name != "FishingPresentationState" || recordType.Namespace != Namespace ||
                !recordType.IsClass || !recordType.IsNotPublic || recordType.IsNested ||
                recordType.BaseType != typeof(object) || !recordType.IsSealed || recordType.IsGenericType)
                diagnostics.Add(Diagnostic(recordType.Name, "runtime type is not the pinned internal sealed fishing presentation record"));

            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
            {
                foreach (FieldInfo field in current.GetFields(DeclaredMembers))
                {
                    if (fields.ContainsKey(field.Name))
                        diagnostics.Add(Diagnostic(field.Name, "the record shadows or duplicates a declared field"));
                    else
                        fields.Add(field.Name, field);
                }
            }

            foreach (var expected in Fields)
            {
                if (!fields.TryGetValue(expected.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        Payload, expected.Key, "the pinned mutable field is missing"));
                    continue;
                }
                if (field.DeclaringType != recordType || !field.IsPublic || field.IsStatic ||
                    field.IsInitOnly || field.IsLiteral || field.FieldType != expected.Value.Type)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        Payload, expected.Key,
                        "fishing presentation members must remain directly declared public mutable instance fields of the exact CLR type"));
            }

            foreach (var actual in fields)
                if (!Fields.ContainsKey(actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        Payload, actual.Key, "the fishing presentation type acquired an unclassified field"));

            PropertyInfo[] properties = recordType.GetProperties(DeclaredMembers);
            if (properties.Length != 0)
                diagnostics.Add(Diagnostic("properties", "the pinned record exposes mutable fields and no properties"));
            ConstructorInfo[] constructors = recordType.GetConstructors(Constructors);
            if (constructors.Length != 1 || !constructors[0].IsPublic ||
                constructors[0].GetParameters().Length != 0 || recordType.TypeInitializer != null)
                diagnostics.Add(Diagnostic(".ctor", "the internal record must retain only its public parameterless CLR constructor"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> readSource)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (readSource == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceFileMissing,
                    Payload, string.Empty, "no source reader was supplied"));
                return diagnostics.ToArray();
            }

            string sync = readSource(SyncFile);
            string codec = readSource(StateFile);
            string steam = readSource(SteamFile);
            foreach (var expected in Fields)
            {
                FieldSpec spec = expected.Value;
                CheckMethod(sync, spec.IsFraming ? "private void Send(" : "private void PublishLocal(",
                    spec.Capture, expected.Key + " capture", diagnostics);
                CheckMethod(codec, "internal static byte[] Serialize(",
                    spec.Write, expected.Key + " writer", diagnostics);
                CheckMethod(codec, "internal static bool TryDeserialize(",
                    spec.Read, expected.Key + " reader", diagnostics);
                if (!spec.IsFraming)
                {
                    string renderMarker = expected.Key == "Active" || expected.Key == "CanTakeOut"
                        ? "private void Receive("
                        : expected.Key == "RodPosition" || expected.Key == "FishPosition" ||
                          expected.Key == "RodSize" || expected.Key == "Progress"
                            ? "private static FishingUiFrame GetUiFrame("
                            : "private bool RenderRemote(";
                    CheckMethod(sync, renderMarker, spec.Render,
                        expected.Key + " passive presentation consumer", diagnostics);
                }
            }

            CheckMethod(sync, "private void Receive(", "remote.State = state;", "retained receiver state", diagnostics);
            CheckMethod(sync, "private void Receive(", "lastSequences[sender.m_SteamID] = cursor;",
                "sender sequence tombstone", diagnostics);
            CheckMethod(sync, "private void Receive(", "session.Manager.GetRemoteSessionIncarnation(sender.m_SteamID, out _);",
                "transport incarnation keys the sender cursor", diagnostics);
            CheckMethod(sync, "private void Receive(", "PoseStamp.IsPoseNotOlder(previous.Pose, pose)",
                "pose order through the arbiter comparator", diagnostics);
            CheckMethod(sync, "private void Send(", "localPoseSequence = state.PoseSequence;",
                "pose counter commit after successful serialization", diagnostics);
            CheckMethod(sync, "private void PublishLocal(", "if (!FishingPresentationCodec.EnsureWireFieldCoverage() || !IsCurrentSession(session)) return;",
                "local capture schema gate", diagnostics);
            CheckMethod(sync, "private void Send(", "if (!FishingPresentationCodec.EnsureWireFieldCoverage() || !IsCurrentSession(session)) return;",
                "send sequence schema gate", diagnostics);
            CheckMethod(sync, "private void Send(", "localSequence = state.Sequence;",
                "send sequence commit after successful serialization", diagnostics);
            CheckMethod(codec, "internal static byte[] Serialize(", "!EnsureWireFieldCoverage() || !IsValid(state)",
                "codec writer schema gate", diagnostics);
            CheckMethod(codec, "internal static bool TryDeserialize(", "if (!EnsureWireFieldCoverage() || payload == null ||",
                "codec reader schema gate", diagnostics);
            CheckMethod(sync, "private void Receive(", "!FishingPresentationCodec.EnsureWireFieldCoverage() ||",
                "receiver admission schema gate", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(", "!FishingPresentationCodec.EnsureWireFieldCoverage() ||",
                "render continuation schema gate", diagnostics);
            CheckMethod(steam, "public void BroadcastFishingPresentation(byte[] payload, bool reliable)",
                "if (!Multiplayer.FishingPresentationCodec.EnsureWireFieldCoverage() || payload == null) return;",
                "Steam handoff schema gate", diagnostics);
            CheckMethod(sync, "private bool IsCurrentPeer(", "session.Online.IsRemotePlayer(sender)",
                "exact authenticated sender admission", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(", "session.Online.GetRemotePlayerComponent(sender)",
                "sender-derived avatar resolution", diagnostics);
            CheckMethod(sync, "private bool IsCurrentAcceptedPresentation(",
                "IsCurrentRemoteIdentity(sender.m_SteamID, remote, expectedState)",
                "retained state identity recheck", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(", "wrapper.SetInteger(\"global_state\"",
                "remote actor animation sink", diagnostics);
            CheckMethod(sync, "private bool IsCurrentSession(",
                "session.Manager.IsStateReceiverSessionBound(session.Binding)",
                "captured actor-operation session binding", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(",
                "!IsCurrentRenderTarget(session, sender, remote, state, player, actor)",
                "captured sender/player/state render revalidation", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(", "remote.Actor = actor;",
                "captured remote actor cleanup target", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(", "remote.FishRenderer = fishRenderer;",
                "captured remote fish renderer target", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(", "remote.FishShadowRenderer = fishShadowRenderer;",
                "captured remote fish-shadow renderer target", diagnostics);
            CheckMethod(sync, "private bool IsCurrentRenderTarget(",
                "ReferenceEquals(remote.FishRenderer, player.fish)",
                "renderer identity continuation fence", diagnostics);
            CheckMethod(sync, "private bool IsCurrentRenderTarget(",
                "ReferenceEquals(remote.FishShadowRenderer, player.fishadow)",
                "fish-shadow renderer identity continuation fence", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(",
                "!ReferenceEquals(remote.FishRenderer, player.fish)",
                "renderer replacement rebind site", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(", "remote.FishRenderer.sprite = fishSprite;",
                "captured fish renderer visual sink", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(", "remote.FishShadowRenderer.sprite = shadowSprite;",
                "captured fish-shadow renderer visual sink", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(", "remote.Session = session;",
                "captured remote application session", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(", "remote.Online = session.Online;",
                "captured remote online manager", diagnostics);
            CheckMethod(sync, "private bool RenderRemote(", "remote.RenderGeneration = renderGeneration;",
                "remote render resource generation", diagnostics);
            CheckMethod(sync, "private bool AbortRemoteRender(",
                "remote.RenderGeneration != renderGeneration ||",
                "stale render resource cleanup fence", diagnostics);
            CheckMethod(sync, "private void RemoveRemote(", "RestoreRemoteActorVisuals(cleanup);",
                "captured actor and player cleanup target", diagnostics);
            CheckMethod(sync, "private void RemoveRemote(",
                "cleanup.ControlledAnimator.speed = cleanup.OriginalAnimatorSpeed;",
                "captured animator restoration independent of schema", diagnostics);
            CheckMethod(sync, "private void RemoveRemote(",
                "TryClearCapturedRemoteWorkAnimation(id, cleanup)",
                "captured session/online cleanup target", diagnostics);
            CheckMethod(sync, "internal void OnPeerLeftLobby(", "lastSequences.Remove(peer.m_SteamID);",
                "peer departure retires the old cursor", diagnostics);
            CheckBefore(sync, "internal void OnPeerLeftLobby(", "lastSequences.Remove(peer.m_SteamID);",
                "RemoveRemote(peer.m_SteamID, \"peer left lobby\")",
                "peer departure cursor retirement before callback-capable cleanup", diagnostics);
            CheckMethod(sync, "private static RemoteCleanup CaptureRemoteCleanup(",
                "FishRenderer = remote?.FishRenderer,", "captured fish renderer cleanup target", diagnostics);
            CheckMethod(sync, "private static RemoteCleanup CaptureRemoteCleanup(",
                "FishShadowRenderer = remote?.FishShadowRenderer,", "captured shadow renderer cleanup target", diagnostics);
            CheckMethod(sync, "private void RestoreRemoteActorVisuals(",
                "cleanup.FishRenderer.sprite = null;", "captured fish renderer cleanup", diagnostics);
            CheckMethod(sync, "private void RestoreRemoteActorVisuals(",
                "cleanup.FishShadowRenderer.sprite = null;", "captured shadow renderer cleanup", diagnostics);
            CheckMethod(sync, "private void RemoveRemote(",
                "CanResetCapturedRemoteAnimation(id, cleanup, character)",
                "captured-target fallback animation cleanup fence", diagnostics);
            CheckMethod(sync, "private bool CanResetCapturedRemoteAnimation(",
                "ReferenceEquals(cleanup.Actor.components?.character, character)",
                "exact character target revalidation", diagnostics);
            CheckMethod(sync, "private bool CanResetCapturedRemoteAnimation(",
                "IsCurrentCapturedSession(cleanup.Session)",
                "captured session revalidation before fallback animation mutation", diagnostics);
            CheckMethod(sync, "private bool HasSuccessorRemoteOwner(",
                "pair.Key == peerId ||", "successor peer render ownership fence", diagnostics);
            CheckMethod(sync, "private bool HasSuccessorRemoteOwner(",
                "ReferenceEquals(candidate.Actor, actor)", "successor actor render ownership fence", diagnostics);
            CheckMethod(sync, "private bool TryClearCapturedRemoteWorkAnimation(",
                "HasSuccessorRemoteOwner(id, cleanup, cleanup.Actor)",
                "successor ownership fence before native animation cleanup", diagnostics);
            CheckMethod(sync, "private void RestoreRemoteActorVisuals(",
                "HasSuccessorRemoteOwner(cleanup.PeerId, cleanup, cleanup.FishRenderer)",
                "successor ownership fence before renderer cleanup", diagnostics);
            CheckMethod(sync, "private void RestoreRemoteActorVisuals(",
                "HasSuccessorRemoteOwner(cleanup.PeerId, cleanup, cleanup.FishShadowRenderer)",
                "successor ownership fence before shadow renderer cleanup", diagnostics);
            CheckMethod(sync, "private void RestoreRemoteActorVisuals(",
                "HasSuccessorRemoteOwner(cleanup.PeerId, cleanup, cleanup.Actor)",
                "successor ownership fence before actor visual cleanup", diagnostics);
            CheckMethod(sync, "private void LateUpdate()",
                "if (!IsSyncEnabled || !IsOnline || isUpdating) return;",
                "non-reentrant peer update iteration", diagnostics);
            CheckMethod(sync, "private void ClearRemotes()",
                "cleanupSnapshot.Add(CaptureRemoteCleanup(pair.Key, pair.Value));",
                "dedicated cleanup snapshot", diagnostics);
            CheckMethod(sync, "private void ClearRemotes()", "clearRemotesRequested = true;",
                "nested clear coalescing", diagnostics);
            string captureSession = MethodBody(sync, "private bool TryCaptureSession(");
            if (captureSession != null && captureSession.IndexOf("localSequence = 0", StringComparison.Ordinal) >= 0)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceTokenMissing,
                    Payload, "Sequence", "same-lobby session-target replacement must retain the local wire sequence"));
            CheckMethod(sync, "private void Receive(",
                "IsCurrentAcceptedPresentation(session, sender, remote, priorState, state.Sequence)",
                "receiver continuation sequence and prior-state revalidation", diagnostics);
            CheckSendCommitOrdering(sync, diagnostics);
            CheckFishIdentityIsVisualOnly(sync, diagnostics);
            return diagnostics.ToArray();
        }

        private static Dictionary<string, FieldSpec> BuildFields()
        {
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Sequence"] = new FieldSpec(typeof(uint), "state.Sequence = unchecked(localSequence + 1);",
                    "writer.Write(state.Sequence);", "Sequence = sequence,", "state.Sequence"),
                ["PoseSequence"] = new FieldSpec(typeof(uint), "state.PoseSequence = unchecked(localPoseSequence + 1);",
                    "writer.Write(state.PoseSequence);", "PoseSequence = poseSequence,", "state.PoseSequence"),
                ["ActionSequence"] = new FieldSpec(typeof(uint), "state.ActionSequence = session.Manager.CurrentLocalActionSequence();",
                    "writer.Write(state.ActionSequence);", "ActionSequence = actionSequence,", "state.ActionSequence"),
                ["OwnerKind"] = new FieldSpec(typeof(byte), "state.OwnerKind = FishingPresentationCodec.OwnerKindFishing;",
                    "writer.Write(state.OwnerKind);", "OwnerKind = ownerKind,", "state.OwnerKind"),
                ["Active"] = new FieldSpec(typeof(bool), "Active = true,", "state.Active ? ActiveFlag : 0",
                    "Active = (flags & ActiveFlag) != 0,", "if (!state.Active)"),
                ["Phase"] = new FieldSpec(typeof(byte), "Phase = (byte)gui.state,", "writer.Write(state.Phase);",
                    "Phase = reader.ReadByte(),", "wrapper.SetInteger(\"fishing_state\", state.Phase);"),
                ["FacingRight"] = new FieldSpec(typeof(bool), "FacingRight = gui.is_to_right,",
                    "state.FacingRight ? FacingRightFlag : 0", "FacingRight = (flags & FacingRightFlag) != 0,",
                    "state.FacingRight"),
                ["Distance"] = new FieldSpec(typeof(byte), "Distance = gui.state >= FishingGUI.FishingState.WaitingForBite",
                    "writer.Write(state.Distance);", "Distance = reader.ReadByte(),", "state.Distance);"),
                ["CanTakeOut"] = new FieldSpec(typeof(bool), "CanTakeOut = gui.can_take_out,",
                    "state.CanTakeOut ? CanTakeOutFlag : 0", "CanTakeOut = (flags & CanTakeOutFlag) != 0,",
                    "remote.State = state;"),
                ["Success"] = new FieldSpec(typeof(bool), "Success = gui.state == FishingGUI.FishingState.TakingOut",
                    "state.Success ? SuccessFlag : 0", "Success = (flags & SuccessFlag) != 0,",
                    "state.Success && !string.IsNullOrEmpty(state.FishItemId)"),
                ["FishItemId"] = new FieldSpec(typeof(string), "state.FishItemId = (FishField?.GetValue(gui) as Item)?.id ?? string.Empty;",
                    "StrictUtf8.GetBytes(state.FishItemId)",
                    "candidate.FishItemId = StrictUtf8.GetString(reader.ReadBytes(fishItemBytes));",
                    "? state.FishItemId : string.Empty;"),
                ["RodPosition"] = new FieldSpec(typeof(float), "state.RodPosition = gui.fishing_rod != null",
                    "writer.Write(state.RodPosition);", "RodPosition = reader.ReadSingle(),", "RodPosition = state.RodPosition"),
                ["FishPosition"] = new FieldSpec(typeof(float), "state.FishPosition = gui.fish_tf != null",
                    "writer.Write(state.FishPosition);", "FishPosition = reader.ReadSingle(),", "FishPosition = state.FishPosition"),
                ["RodSize"] = new FieldSpec(typeof(float), "state.RodSize = gui.fishing_rod != null",
                    "writer.Write(state.RodSize);", "RodSize = reader.ReadSingle(),", "RodSize = state.RodSize"),
                ["Progress"] = new FieldSpec(typeof(float), "state.Progress = gui.progress_bar != null",
                    "writer.Write(state.Progress);", "Progress = reader.ReadSingle(),", "Progress = state.Progress"),
                ["AnimationHash"] = new FieldSpec(typeof(int), "state.AnimationHash = info.fullPathHash;",
                    "writer.Write(state.AnimationHash);", "AnimationHash = reader.ReadInt32(),", "state.AnimationHash != 0"),
                ["AnimationTime"] = new FieldSpec(typeof(float), "state.AnimationTime = Mathf.Max(0f, info.normalizedTime);",
                    "writer.Write(state.AnimationTime);", "AnimationTime = reader.ReadSingle(),", "state.AnimationTime, state.AnimationLength"),
                ["AnimationSpeed"] = new FieldSpec(typeof(float), "state.AnimationSpeed = Mathf.Clamp(animator.speed * info.speed * info.speedMultiplier, 0f, 10f);",
                    "writer.Write(state.AnimationSpeed);", "AnimationSpeed = reader.ReadSingle(),", "state.AnimationSpeed,"),
                ["AnimationLength"] = new FieldSpec(typeof(float), "state.AnimationLength = Mathf.Clamp(info.length, 0f, 120f);",
                    "writer.Write(state.AnimationLength);", "AnimationLength = reader.ReadSingle()", "state.AnimationLength, state.AnimationSpeed"),
            };
        }

        private static void CheckMethod(string source, string marker, string token, string role,
            List<StateFieldDiagnostic> diagnostics)
        {
            string body = MethodBody(source, marker);
            if (body == null || body.IndexOf(token, StringComparison.Ordinal) < 0)
                diagnostics.Add(new StateFieldDiagnostic(body == null
                        ? StateFieldDiagnosticCode.SourceFileMissing
                        : StateFieldDiagnosticCode.SourceTokenMissing,
                    Payload, string.Empty, "the " + role + " source token is unavailable"));
        }

        private static void CheckSendCommitOrdering(string source, List<StateFieldDiagnostic> diagnostics)
        {
            string body = MethodBody(source, "private void Send(");
            int serialize = body?.IndexOf("FishingPresentationCodec.Serialize(state)", StringComparison.Ordinal) ?? -1;
            int reject = body?.IndexOf("if (payload == null", StringComparison.Ordinal) ?? -1;
            int commit = body?.IndexOf("localSequence = state.Sequence;", StringComparison.Ordinal) ?? -1;
            if (serialize < 0 || reject < serialize || commit < reject)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceTokenMissing,
                    Payload, "Sequence", "the sender sequence must not advance before schema-gated serialization succeeds"));
        }

        private static void CheckBefore(string source, string marker, string firstToken,
            string secondToken, string role, List<StateFieldDiagnostic> diagnostics)
        {
            string body = MethodBody(source, marker);
            int first = body?.IndexOf(firstToken, StringComparison.Ordinal) ?? -1;
            int second = body?.IndexOf(secondToken, StringComparison.Ordinal) ?? -1;
            if (first < 0 || second < 0 || first >= second)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceTokenMissing,
                    Payload, "Sequence", "the " + role + " ordering is unavailable"));
        }

        private static void CheckFishIdentityIsVisualOnly(string source,
            List<StateFieldDiagnostic> diagnostics)
        {
            string body = MethodBody(source, "private bool RenderRemote(");
            string[] forbidden = { "TakeOut(", "ConsumeBait", "AddItem(", "RemoveItem(", "CatchItem(" };
            if (body == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceFileMissing,
                    Payload, "Success/FishItemId", "the passive render method is unavailable"));
                return;
            }
            for (int i = 0; i < forbidden.Length; i++)
                if (body.IndexOf(forbidden[i], StringComparison.Ordinal) >= 0)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                        Payload, "Success/FishItemId", "catch/fishing inventory authority is outside visual presentation"));
        }

        private static string MethodBody(string source, string marker)
        {
            if (source == null) return null;
            int start = source.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) return string.Empty;
            int open = source.IndexOf('{', start);
            if (open < 0) return string.Empty;
            int depth = 0;
            for (int i = open; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}' && --depth == 0) return source.Substring(start, i - start + 1);
            }
            return string.Empty;
        }

        private static StateFieldDiagnostic Diagnostic(string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, Payload, field, message);
    }
}
