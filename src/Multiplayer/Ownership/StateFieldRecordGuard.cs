using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Runtime gate that refuses a boundary whose record type no longer matches
    /// its field manifest. The member list comes from reflection over the live
    /// type, so a game or mod update that adds a member the manifest does not
    /// classify stops the boundary instead of being written with no owner.
    /// Verdicts are cached for the exact payload and type, never borrowed by a
    /// different record shape. A refusal is reported once rather than per frame.
    /// </summary>
    public static class StateFieldRecordGuard
    {
        private const BindingFlags InstanceFields =
            BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly object Sync = new object();

        // An explicit comparer: the default one for a KeyValuePair key falls back
        // to reflection-based struct equality, which boxes on every lookup.
        private static readonly ConcurrentDictionary<KeyValuePair<string, Type>, bool> Verdicts =
            new ConcurrentDictionary<KeyValuePair<string, Type>, bool>(VerdictKeyComparer.Instance);

        private sealed class VerdictKeyComparer : IEqualityComparer<KeyValuePair<string, Type>>
        {
            internal static readonly VerdictKeyComparer Instance = new VerdictKeyComparer();

            public bool Equals(KeyValuePair<string, Type> x, KeyValuePair<string, Type> y) =>
                string.Equals(x.Key, y.Key, StringComparison.Ordinal) && x.Value == y.Value;

            public int GetHashCode(KeyValuePair<string, Type> key)
            {
                unchecked
                {
                    int hash = key.Key != null ? StringComparer.Ordinal.GetHashCode(key.Key) : 0;
                    return (hash * 397) ^ (key.Value != null ? key.Value.GetHashCode() : 0);
                }
            }
        }

        private static readonly ConcurrentDictionary<string, string> NormalizedPayloadIds =
            new ConcurrentDictionary<string, string>();

        /// <summary>
        /// True when every member of the record type is declared or explicitly
        /// ignored, and every declared field still exists on the type.
        /// </summary>
        public static bool EnsureCoverage(string payloadId, Type recordType)
        {
            if (string.IsNullOrEmpty(payloadId) || recordType == null)
                return false;
            string payload;
            if (!NormalizedPayloadIds.TryGetValue(payloadId, out payload))
            {
                payload = payloadId.Trim().ToLowerInvariant();
                NormalizedPayloadIds.TryAdd(payloadId, payload);
            }
            if (string.IsNullOrEmpty(payload))
                return false;

            var key = new KeyValuePair<string, Type>(payload, recordType);
            bool cached;
            if (Verdicts.TryGetValue(key, out cached))
                return cached;

            // Names alone cannot authorize an unknown payload or a manifest
            // whose declared ownership/dispositions disagree with its policies.
            var diagnostics = new List<StateFieldDiagnostic>(StateFieldManifest.Validate(payload));
            if (diagnostics.Count == 0)
            {
                if (RunningGameJoinResponseVocabulary.IsPayload(payload))
                    diagnostics.AddRange(RunningGameJoinResponseVocabulary.ValidateRecordType(payload, recordType));
                else if (WorldParticipantRosterVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WorldParticipantRosterVocabulary.ValidateRecordType(payload, recordType));
                else if (CharacterCosmeticsVocabulary.IsPayload(payload))
                    diagnostics.AddRange(CharacterCosmeticsVocabulary.ValidateRecordType(payload, recordType));
                else if (BaselineEnvelopeWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(BaselineEnvelopeWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (TechnologySnapshotWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(TechnologySnapshotWireVocabulary.ValidateRecordType(payload, recordType));
                else if (WorkerRegistryWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WorkerRegistryWireVocabulary.ValidateRecordType(payload, recordType));
                else if (QuestMessageWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(QuestMessageWireVocabulary.ValidateRecordType(payload, recordType));
                else if (QuestSnapshotWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(QuestSnapshotWireVocabulary.ValidateRecordType(payload, recordType));
                else if (DungeonSnapshotWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(DungeonSnapshotWireVocabulary.ValidateRecordType(payload, recordType));
                else if (PlayerMovementWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(PlayerMovementWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (FishingRecipeUnlockWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(FishingRecipeUnlockWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (RefugeeSnapshotWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(RefugeeSnapshotWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (TavernSnapshotWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(TavernSnapshotWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (CraftSnapshotWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(CraftSnapshotWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (CraftMessageWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(CraftMessageWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (ZoneNavSnapshotWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(ZoneNavSnapshotWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (ZoneNavWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(ZoneNavWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (PlayerTradeWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(PlayerTradeWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (PlayerTradeReadinessWireVocabulary.IsStatePayload(payload) ||
                         PlayerTradeReadinessWireVocabulary.IsRequestPayload(payload))
                    diagnostics.AddRange(PlayerTradeReadinessWireVocabulary.ValidateRecordType(payload, recordType));
                else if (FishingPresentationWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(FishingPresentationWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (InventorySnapshotV2WireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(InventorySnapshotV2WireProtocolVocabulary.ValidateRecordType(recordType));
                else if (InventoryOperationV3WireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(InventoryOperationV3WireProtocolVocabulary.ValidateRecordType(recordType));
                else if (WorldEntryLoadAttemptWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WorldEntryLoadAttemptWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                else if (!WeatherWireProtocolVocabulary.IsPayload(payload) &&
                         !TimeSyncWireProtocolVocabulary.IsPayload(payload) &&
                         !PlayerMovementWireProtocolVocabulary.IsPayload(payload) &&
                         !FishingRecipeUnlockWireProtocolVocabulary.IsPayload(payload) &&
                         !RefugeeSnapshotWireProtocolVocabulary.IsPayload(payload) &&
                         !TavernSnapshotWireProtocolVocabulary.IsPayload(payload) &&
                         !CraftSnapshotWireProtocolVocabulary.IsPayload(payload) &&
                         !CraftMessageWireProtocolVocabulary.IsPayload(payload) &&
                         !ZoneNavSnapshotWireProtocolVocabulary.IsPayload(payload) &&
                         !ZoneNavWireProtocolVocabulary.IsPayload(payload) &&
                         !PlayerTradeWireProtocolVocabulary.IsPayload(payload) &&
                         !PlayerTradeReadinessWireVocabulary.IsPayload(payload) &&
                         !InventorySnapshotV2WireProtocolVocabulary.IsPayload(payload) &&
                         !InventoryOperationV3WireProtocolVocabulary.IsPayload(payload) &&
                         !FishingPresentationWireProtocolVocabulary.IsPayload(payload) &&
                         !WorldEntryLoadAttemptWireProtocolVocabulary.IsPayload(payload) &&
                         !QuestMessageWireVocabulary.IsPayload(payload) &&
                         !QuestSnapshotWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(StateFieldManifest.AuditMemberCoverage(payload, MemberNames(recordType)));
                if (diagnostics.Count == 0 && WgoWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WgoWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                if (diagnostics.Count == 0 && WeatherWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WeatherWireProtocolVocabulary.ValidateRecordType(payload, recordType));
                if (diagnostics.Count == 0 && WeatherNativeRecordVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WeatherNativeRecordVocabulary.ValidateRecordType(payload, recordType));
                if (diagnostics.Count == 0 && TimeSyncWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(TimeSyncWireProtocolVocabulary.ValidateRecordType(payload, recordType));
            }
            bool valid = diagnostics.Count == 0;

            // Commit before a diagnostic callback can re-enter this boundary.
            lock (Sync)
            {
                if (Verdicts.TryGetValue(key, out cached))
                    return cached;
                Verdicts[key] = valid;
            }
            if (!valid)
                StateFieldManifest.ReportCoverageFailures(diagnostics.ToArray());
            return valid;
        }

        /// <summary>The instance member names of a record type, bounded.</summary>
        public static string[] MemberNames(Type recordType)
        {
            if (recordType == null)
                return new string[0];

            var names = new List<string>();
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
            {
                FieldInfo[] fields = current.GetFields(InstanceFields);
                for (int i = 0; i < fields.Length; i++)
                    names.Add(fields[i].Name);
            }
            return names.ToArray();
        }

        /// <summary>
        /// Clears cached verdicts. Intended for a new application session or
        /// deterministic tests; it does not change the manifest.
        /// </summary>
        public static void ResetVerdicts()
        {
            lock (Sync)
                Verdicts.Clear();
        }
    }
}
