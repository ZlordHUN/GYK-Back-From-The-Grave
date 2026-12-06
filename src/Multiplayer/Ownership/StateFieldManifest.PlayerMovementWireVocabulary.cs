using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for PlayerMovementMessage. The fifteen stored
    /// properties pin session framing and actor-session presentation. HasState
    /// is a locally derived getter, while Opcode selects the serialized outer
    /// frame opcode and is not part of the fixed body. Pose installs land on
    /// the sender's current remote peer record, never on a durable save sink.
    /// </summary>
    internal static class PlayerMovementWireProtocolVocabulary
    {
        private const BindingFlags InstanceMembers = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags StaticMembers = BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const string RecordFile = "Network/Protocol/PlayerMovementMessage.cs";
        private const string MovementFile = "Network/Session/OnlineCoopManager.Movement.cs";
        private const string AnimationFile = "Network/Session/OnlineCoopManager.Animation.cs";

        private sealed class FieldSpec
        {
            internal FieldSpec(string typeSignature, StateOwnershipKind owner, StateFieldLane lane,
                StateFieldDisposition disposition, bool serialized, string capture, string codec,
                string install, string installFile)
            {
                TypeSignature = typeSignature;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                Serialized = serialized;
                Capture = capture;
                Codec = codec;
                Install = install;
                InstallFile = installFile;
            }

            internal string TypeSignature { get; }
            internal StateOwnershipKind Owner { get; }
            internal StateFieldLane Lane { get; }
            internal StateFieldDisposition Disposition { get; }
            internal bool Serialized { get; }
            internal string Capture { get; }
            internal string Codec { get; }
            internal string Install { get; }
            internal string InstallFile { get; }
            internal bool HasBackingField => !string.Equals(Install, "<derived>", StringComparison.Ordinal);
        }

        private static readonly Dictionary<string, FieldSpec> Fields = BuildFields();

        internal static bool IsPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.PlayerMovementMessagePayloadId,
                StringComparison.OrdinalIgnoreCase);

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            IsPayload(payloadId) && fieldName != null && Fields.ContainsKey(fieldName);

        internal static bool EnsureAllCoverage() => StateFieldRecordGuard.EnsureCoverage(
            StateFieldManifest.PlayerMovementMessagePayloadId, RuntimeType());

        internal static string[] GetExpectedPhysicalFields()
        {
            var fields = new List<string>();
            foreach (var pair in Fields)
                if (pair.Value.HasBackingField)
                    fields.Add("<" + pair.Key + ">k__BackingField");
            fields.Sort(StringComparer.Ordinal);
            return fields.ToArray();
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
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                            payloadId, rule.FieldName, "PlayerMovementMessage member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (var expected in Fields)
            {
                if (!actual.TryGetValue(expected.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, expected.Key, "the pinned movement record requires this exact logical member"));
                    continue;
                }
                FieldSpec spec = expected.Value;
                bool matches = rule.Ownership == spec.Owner && rule.Lane == spec.Lane &&
                    rule.Disposition == spec.Disposition && rule.Serialized == spec.Serialized &&
                    rule.AnchorKind == StateFieldAnchor.PlayerMovementWireField &&
                    string.Equals(rule.AnchorName, expected.Key, StringComparison.Ordinal) &&
                    string.Equals(rule.CaptureToken, spec.Capture, StringComparison.Ordinal) &&
                    string.Equals(rule.CodecToken, spec.Codec, StringComparison.Ordinal) &&
                    string.Equals(rule.InstallToken, spec.Install == "<derived>" ? string.Empty : spec.Install,
                        StringComparison.Ordinal) &&
                    string.Equals(rule.CaptureFile, RecordFile, StringComparison.Ordinal) &&
                    string.Equals(rule.CodecFile, spec.Serialized ? RecordFile : string.Empty, StringComparison.Ordinal) &&
                    string.Equals(rule.InstallFile, spec.InstallFile, StringComparison.Ordinal) &&
                    string.IsNullOrEmpty(rule.SerializationCondition);
                if (!matches)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                        payloadId, expected.Key,
                        "owner, lane, disposition, serialization, role sites or exact movement anchor differs from the pinned vocabulary"));
                actual.Remove(expected.Key);
            }
            foreach (var unexpected in actual)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                    payloadId, unexpected.Key, "member is outside the pinned movement vocabulary"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the PlayerMovementMessage record type is unavailable"));
                return diagnostics.ToArray();
            }
            if (recordType.Name != "PlayerMovementMessage" ||
                recordType.Namespace != "GraveyardKeeperCoop.Network" || !recordType.IsNotPublic)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, recordType.Name, "runtime type is not the pinned internal PlayerMovementMessage record"));
            if (recordType.BaseType != typeof(object) || !recordType.IsSealed)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                    payloadId, recordType.Name, "PlayerMovementMessage must be sealed and declare its complete shape directly"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(InstanceMembers))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                        payloadId, property.Name, "the movement record declares a duplicate property"));
                else properties.Add(property.Name, property);
            }

            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(InstanceMembers))
                    if (fields.ContainsKey(field.Name))
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                            payloadId, field.Name, "the movement record shadows an inherited or declared backing field"));
                    else fields.Add(field.Name, field);

            var expectedPhysical = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in Fields)
            {
                string propertyName = pair.Key;
                string backingName = "<" + propertyName + ">k__BackingField";
                FieldSpec spec = pair.Value;
                PropertyInfo property;
                if (!properties.TryGetValue(propertyName, out property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, propertyName, "the pinned movement logical property is missing"));
                    continue;
                }
                if (!string.Equals(BaselineEnvelopeWireProtocolVocabulary.TypeSignature(property.PropertyType),
                        spec.TypeSignature, StringComparison.Ordinal) || property.GetIndexParameters().Length != 0 ||
                    property.GetMethod == null || !property.GetMethod.IsAssembly || property.SetMethod != null)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, propertyName, "the movement property type or internal getter-only shape changed"));

                if (!spec.HasBackingField)
                {
                    if (fields.ContainsKey(backingName) || !ReturnsConstantTrue(property.GetMethod))
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                            payloadId, propertyName, "HasState must remain a derived getter returning true with no backing field"));
                    continue;
                }

                expectedPhysical.Add(backingName);
                if (!fields.TryGetValue(backingName, out FieldInfo backing))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, propertyName, "the exact private readonly movement backing field is missing"));
                else if (!backing.IsPrivate || backing.IsStatic || !backing.IsInitOnly ||
                    !string.Equals(BaselineEnvelopeWireProtocolVocabulary.TypeSignature(backing.FieldType),
                        spec.TypeSignature, StringComparison.Ordinal))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, propertyName, "the movement backing field name, visibility, readonly status or type changed"));
            }

            foreach (var actual in properties)
                if (!Fields.ContainsKey(actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payloadId, actual.Key, "PlayerMovementMessage has an unclassified logical property"));
            foreach (var actual in fields)
                if (!expectedPhysical.Contains(actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payloadId, actual.Key, "PlayerMovementMessage has an unclassified physical field"));
            foreach (FieldInfo field in recordType.GetFields(StaticMembers))
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                    payloadId, field.Name, "PlayerMovementMessage must not declare static schema state"));

            ConstructorInfo[] constructors = recordType.GetConstructors(BindingFlags.Instance |
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (constructors.Length != 1 || !constructors[0].IsPrivate || constructors[0].GetParameters().Length != 15)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                    payloadId, recordType.Name, "the complete record must have one private fifteen-argument constructor"));
            return diagnostics.ToArray();
        }

        private static bool ReturnsConstantTrue(MethodInfo getter)
        {
            if (getter == null || getter.ReturnType != typeof(bool)) return false;
            MethodBody body = getter.GetMethodBody();
            byte[] il = body?.GetILAsByteArray();
            return il != null && il.Length == 2 && il[0] == 0x17 && il[1] == 0x2a;
        }

        private static Type RuntimeType() => typeof(PlayerMovementWireProtocolVocabulary).Assembly.GetType(
            "GraveyardKeeperCoop.Network.PlayerMovementMessage", false);

        private static Dictionary<string, FieldSpec> BuildFields()
        {
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["LobbyId"] = Wire("System.UInt64", "LobbyId = lobbyId;", "writer.Write(message.LobbyId);"),
                ["HostSteamId"] = Wire("System.UInt64", "HostSteamId = hostSteamId;", "writer.Write(message.HostSteamId);"),
                ["SessionEpoch"] = Wire("System.UInt64", "SessionEpoch = sessionEpoch;", "writer.Write(message.SessionEpoch);"),
                ["ActorSteamId"] = Wire("System.UInt64", "ActorSteamId = actorSteamId;", "writer.Write(message.ActorSteamId);"),
                ["SenderNonce"] = Wire("System.UInt64", "SenderNonce = senderNonce;", "writer.Write(message.SenderNonce);"),
                ["Sequence"] = Wire("System.UInt32", "Sequence = sequence;", "writer.Write(message.Sequence);"),
                ["ActionSequence"] = Wire("System.UInt32", "ActionSequence = actionSequence;", "writer.Write(message.ActionSequence);"),
                ["Opcode"] = Wire("GraveyardKeeperCoop.Network.Op", "Opcode = opcode;", "new MsgWriter(message.Opcode, FrameBytes)"),
                ["Position"] = Pose("UnityEngine.Vector3", "Position = position;", "writer.Write(message.Position);",
                    "peer.TargetPosition = sample.Position;", MovementFile),
                ["Direction"] = Pose("UnityEngine.Vector2", "Direction = direction;", "writer.Write(message.Direction);",
                    "peer.Direction = sample.Direction;", MovementFile),
                ["IsMoving"] = Pose("System.Boolean", "IsMoving = isMoving;", "writer.Write(message.IsMoving);",
                    "peer.Moving = sample.IsMoving;", MovementFile),
                ["Velocity"] = Pose("UnityEngine.Vector2", "Velocity = velocity;", "writer.Write(message.Velocity);",
                    "peer.Velocity = sample.Velocity;", MovementFile),
                ["Timestamp"] = Pose("System.Single", "Timestamp = timestamp;", "writer.Write(message.Timestamp);",
                    "ghost?.PushSnapshot(sample.Position, sample.Velocity, sample.Timestamp);", MovementFile),
                ["AnimationState"] = Pose("System.Int32", "AnimationState = animationState;", "writer.Write(message.AnimationState);",
                    "peer.Animation = state;", AnimationFile),
                ["ItemType"] = Pose("System.Int32", "ItemType = itemType;", "writer.Write(message.ItemType);",
                    "peer.ItemType = item;", AnimationFile),
                ["HasState"] = new FieldSpec("System.Boolean", StateOwnershipKind.Derived,
                    StateFieldLane.LocalDerived, StateFieldDisposition.RecomputeLocally, false,
                    "internal bool HasState => true;", string.Empty, "<derived>", string.Empty)
            };
            return fields;
        }

        private static FieldSpec Wire(string type, string capture, string codec) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, true, capture, codec, string.Empty, string.Empty);

        private static FieldSpec Pose(string type, string capture, string codec, string install, string installFile) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.SenderSessionRuntime,
                StateFieldDisposition.InstallSenderSession, true, capture, codec, install, installFile);
    }
}
