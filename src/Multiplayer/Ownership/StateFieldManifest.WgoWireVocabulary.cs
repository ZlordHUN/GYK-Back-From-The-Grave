using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent protocol-40 vocabulary for WGO snapshot records and framing.
    /// This table pins field name, type, owner lane, disposition and whether the
    /// value is physically serialized. The nested record types stay private to
    /// WGOStateSync; only their native-free signatures are listed here.
    /// </summary>
    internal static class WgoWireProtocolVocabulary
    {
        private const BindingFlags InstanceFields = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly Dictionary<string, WgoWireFieldSpec[]> Payloads = BuildPayloads();

        internal static bool IsPayload(string payloadId) =>
            payloadId != null && Payloads.ContainsKey(payloadId.Trim().ToLowerInvariant());

        internal static WgoWireFieldSpec[] GetFields(string payloadId)
        {
            if (payloadId == null || !Payloads.TryGetValue(payloadId.Trim().ToLowerInvariant(), out var fields))
                return new WgoWireFieldSpec[0];
            return (WgoWireFieldSpec[])fields.Clone();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(
            string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (payloadId == null || !Payloads.TryGetValue(payloadId.Trim().ToLowerInvariant(), out var expected))
                return diagnostics.ToArray();

            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
            {
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule != null && !string.IsNullOrEmpty(rule.FieldName))
                        actual[rule.FieldName] = rule;
                }
            }

            for (int i = 0; i < expected.Length; i++)
            {
                WgoWireFieldSpec field = expected[i];
                if (!actual.TryGetValue(field.Name, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, field.Name, "protocol-40 requires this WGO wire field"));
                    continue;
                }
                if (rule.Ownership != field.Ownership || rule.Lane != field.Lane ||
                    rule.Disposition != field.Disposition || rule.Serialized != field.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.WgoWireField ||
                    !string.Equals(rule.AnchorName, field.Name, StringComparison.Ordinal))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                        payloadId, field.Name,
                        "owner, lane, disposition, serialized flag, or protocol anchor differs from the pinned WGO vocabulary"));
                }
                actual.Remove(field.Name);
            }

            foreach (var unexpected in actual)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                    payloadId, unexpected.Key, "field is outside the pinned protocol-40 WGO vocabulary"));
            }

            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (payloadId == null || !Payloads.TryGetValue(payloadId.Trim().ToLowerInvariant(), out var expected))
                return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the WGO wire record type is unavailable"));
                return diagnostics.ToArray();
            }

            var actual = new Dictionary<string, string>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
            {
                FieldInfo[] fields = current.GetFields(InstanceFields);
                for (int i = 0; i < fields.Length; i++)
                {
                    string signature = TypeSignature(fields[i].FieldType);
                    if (actual.ContainsKey(fields[i].Name))
                    {
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                            payloadId, fields[i].Name, "the WGO wire record shadows an already declared field"));
                    }
                    else
                    {
                        actual.Add(fields[i].Name, signature);
                    }
                }
            }

            for (int i = 0; i < expected.Length; i++)
            {
                WgoWireFieldSpec field = expected[i];
                if (!actual.TryGetValue(field.Name, out string actualType))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, field.Name, "the typed WGO record no longer contains this wire field"));
                    continue;
                }
                if (!string.Equals(field.TypeSignature, actualType, StringComparison.Ordinal))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, field.Name, "expected " + field.TypeSignature + " but found " + actualType));
                }
                actual.Remove(field.Name);
            }

            foreach (var unexpected in actual)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                    payloadId, unexpected.Key, "the typed WGO record contains an unclassified field"));
            }
            return diagnostics.ToArray();
        }

        private static string TypeSignature(Type type)
        {
            if (type.IsArray)
                return TypeSignature(type.GetElementType()) + "[]";
            if (!type.IsGenericType)
                return type.FullName ?? type.Name;

            Type definition = type.GetGenericTypeDefinition();
            Type[] arguments = type.GetGenericArguments();
            var signature = new System.Text.StringBuilder(definition.FullName);
            signature.Append('<');
            for (int i = 0; i < arguments.Length; i++)
            {
                if (i > 0) signature.Append(',');
                signature.Append(TypeSignature(arguments[i]));
            }
            signature.Append('>');
            return signature.ToString();
        }

        private static WgoWireFieldSpec[] BuildPayload(string typeName,
            params WgoWireFieldSpec[] fields) => fields;

        private static Dictionary<string, WgoWireFieldSpec[]> BuildPayloads()
        {
            var payloads = new Dictionary<string, WgoWireFieldSpec[]>(StringComparer.Ordinal)
            {
                [StateFieldManifest.WgoSnapshotPayloadId] = BuildPayload("WGOStateSync.WgoStateSnapshot",
                    Session("Version", "System.Byte", true),
                    Session("LobbyId", "System.UInt64", true),
                    Session("HostSteamId", "System.UInt64", true),
                    Session("SessionEpoch", "System.UInt64", true),
                    Session("OriginSteamId", "System.UInt64", true),
                    Session("Sequence", "System.UInt32", true),
                    Session("IsFull", "System.Boolean", true),
                    Derived("HasChanges", "System.Boolean"),
                    Split("Entries", "System.Collections.Generic.List`1<GraveyardKeeperCoop.Multiplayer.WGOStateSync+WgoStateEntry>"),
                    Session("RemovedKeys", "System.Collections.Generic.List`1<GraveyardKeeperCoop.Multiplayer.WGOStateSync+WgoRemovedKey>", true),
                    Derived("CompleteFingerprints", "System.Collections.Generic.Dictionary`2<System.String,System.UInt64>"),
                    Derived("CompleteFingerprint", "System.UInt64"),
                    Session("EntryCount", "System.Int32", true),
                    Session("RemovedCount", "System.Int32", true)),

                [StateFieldManifest.WgoEntryPayloadId] = BuildPayload("WGOStateSync.WgoStateEntry",
                    Session("Key", "System.String", true),
                    CampaignSource("UniqueId", "System.Int64"),
                    CampaignSource("ObjId", "System.String"),
                    CampaignSource("CustomTag", "System.String"),
                    CampaignSource("Position", "UnityEngine.Vector3"),
                    Split("WgoJson", "System.String"),
                    DerivedWire("Fingerprint", "System.UInt64"),
                    CampaignSource("Incarnation", "System.UInt32")),

                [StateFieldManifest.WgoEnvelopeHeaderPayloadId] = BuildPayload("WGOStateSync.WgoEnvelopeHeader",
                    Session("Version", "System.Byte", true),
                    Session("LobbyId", "System.UInt64", true),
                    Session("HostSteamId", "System.UInt64", true),
                    Session("SessionEpoch", "System.UInt64", true),
                    Session("Kind", "System.Byte", true)),

                [StateFieldManifest.WgoSnapshotEnvelopePayloadId] = BuildPayload("WGOStateSync.WgoSnapshotEnvelopeBody",
                    Session("SnapshotLength", "System.Int32", true),
                    Session("SnapshotBytes", "System.Byte[]", true)),

                [StateFieldManifest.WgoBeginEnvelopePayloadId] = BuildPayload("WGOStateSync.WgoBeginEnvelopeBody",
                    Session("OriginSteamId", "System.UInt64", true),
                    Session("TransferId", "System.UInt64", true),
                    Session("TotalBytes", "System.Int32", true),
                    Session("ChunkSize", "System.Int32", true),
                    Session("TotalChunks", "System.Int32", true)),

                [StateFieldManifest.WgoChunkEnvelopePayloadId] = BuildPayload("WGOStateSync.WgoChunkEnvelopeBody",
                    Session("TransferId", "System.UInt64", true),
                    Session("ChunkIndex", "System.Int32", true),
                    Session("PayloadLength", "System.Int32", true),
                    Session("PayloadBytes", "System.Byte[]", true)),

                [StateFieldManifest.WgoEndEnvelopePayloadId] = BuildPayload("WGOStateSync.WgoEndEnvelopeBody",
                    Session("TransferId", "System.UInt64", true))
            };
            return payloads;
        }

        private static WgoWireFieldSpec Session(string name, string type, bool serialized) =>
            new WgoWireFieldSpec(name, type, StateOwnershipKind.SessionRuntime,
                StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming, serialized);

        private static WgoWireFieldSpec CampaignSource(string name, string type) =>
            new WgoWireFieldSpec(name, type, StateOwnershipKind.Campaign,
                StateFieldLane.SharedCampaign, StateFieldDisposition.ReadOnlySource, true);

        private static WgoWireFieldSpec Split(string name, string type) =>
            new WgoWireFieldSpec(name, type, StateOwnershipKind.ContextualSplit,
                StateFieldLane.SharedCampaign, StateFieldDisposition.RecurseIntoChildren, true);

        private static WgoWireFieldSpec Derived(string name, string type) =>
            new WgoWireFieldSpec(name, type, StateOwnershipKind.Derived,
                StateFieldLane.LocalDerived, StateFieldDisposition.RecomputeLocally, false);

        private static WgoWireFieldSpec DerivedWire(string name, string type) =>
            new WgoWireFieldSpec(name, type, StateOwnershipKind.Derived,
                StateFieldLane.LocalDerived, StateFieldDisposition.RecomputeLocally, true);
    }

    internal sealed class WgoWireFieldSpec
    {
        internal WgoWireFieldSpec(string name, string typeSignature, StateOwnershipKind ownership,
            StateFieldLane lane, StateFieldDisposition disposition, bool serialized)
        {
            Name = name;
            TypeSignature = typeSignature;
            Ownership = ownership;
            Lane = lane;
            Disposition = disposition;
            Serialized = serialized;
        }

        internal string Name { get; }
        internal string TypeSignature { get; }
        internal StateOwnershipKind Ownership { get; }
        internal StateFieldLane Lane { get; }
        internal StateFieldDisposition Disposition { get; }
        internal bool Serialized { get; }
    }
}
