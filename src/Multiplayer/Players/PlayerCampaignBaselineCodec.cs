using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A targeted campaign-only projection. Character stats, runtime context,
    /// presentation and all native roots stay outside this wire record.
    /// </summary>
    public sealed class PlayerCampaignBaselineSnapshot
    {
        private readonly StateOwnershipValue[] values;

        internal PlayerCampaignBaselineSnapshot(
            ulong originSteamId,
            ulong transportSessionNonce,
            ulong sequence,
            ulong campaignRevision,
            float campaignBodyCapacity,
            StateOwnershipValue[] sourceValues)
        {
            OriginSteamId = originSteamId;
            TransportSessionNonce = transportSessionNonce;
            Sequence = sequence;
            CampaignRevision = campaignRevision;
            CampaignBodyCapacity = campaignBodyCapacity;
            values = sourceValues == null
                ? new StateOwnershipValue[0]
                : (StateOwnershipValue[])sourceValues.Clone();
        }

        public readonly ulong OriginSteamId;
        public readonly ulong TransportSessionNonce;
        public readonly ulong Sequence;
        public readonly ulong CampaignRevision;
        /// <summary>Host campaign-owned Cbody; receiver owner residual and buffs stay local.</summary>
        public readonly float CampaignBodyCapacity;
        public StateOwnershipValue[] Values => (StateOwnershipValue[])values.Clone();

        internal StateOwnershipValue[] CopyValues() => (StateOwnershipValue[])values.Clone();
    }

    /// <summary>
    /// Exact bounded framing for the player campaign readiness lane. The
    /// projection is required to contain every registered default and no
    /// aliases, duplicate keys, non-campaign keys or unknown values.
    /// </summary>
    public static class PlayerCampaignBaselineCodec
    {
        private const string PayloadId = "player-parity-campaign-baseline";
        private static readonly byte[] Magic = { (byte)'P', (byte)'C', (byte)'B', (byte)'1' };
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public const byte Version = 2;
        public const int MaxValueCount = 2048;
        public const int HeaderBytes = 43;
        public const int MaxKeyBytes = StateOwnershipPolicy.MaxReplicatedKeyLength * 4;
        public const int MaxPayloadBytes = HeaderBytes +
            MaxValueCount * (sizeof(ushort) + MaxKeyBytes + sizeof(float));

        public static bool EnsurePayloadCoverage() =>
            StateFieldManifest.IsValidForPublication(PayloadId) &&
            StateFieldRecordGuard.EnsureCoverage(
                PayloadId, typeof(PlayerCampaignBaselineSnapshot));

        public static bool TryCreate(
            ulong originSteamId,
            ulong transportSessionNonce,
            ulong sequence,
            ulong campaignRevision,
            IEnumerable<StateOwnershipValue> sourceValues,
            out PlayerCampaignBaselineSnapshot snapshot)
        {
            return TryCreate(originSteamId, transportSessionNonce, sequence,
                campaignRevision, 0f, sourceValues, out snapshot);
        }

        public static bool TryCreate(
            ulong originSteamId,
            ulong transportSessionNonce,
            ulong sequence,
            ulong campaignRevision,
            float campaignBodyCapacity,
            IEnumerable<StateOwnershipValue> sourceValues,
            out PlayerCampaignBaselineSnapshot snapshot)
        {
            snapshot = null;
            if (!EnsurePayloadCoverage() || originSteamId == 0UL || transportSessionNonce == 0UL ||
                sequence == 0UL || campaignRevision == 0UL || sourceValues == null ||
                !IsValidBodyCapacity(campaignBodyCapacity))
                return false;

            try
            {
                var frozen = new List<StateOwnershipValue>(MaxValueCount);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (StateOwnershipValue value in sourceValues)
                {
                    if (frozen.Count >= MaxValueCount ||
                        string.IsNullOrEmpty(value.Key) ||
                        value.Key.Length > StateOwnershipPolicy.MaxReplicatedKeyLength ||
                        !string.Equals(
                            value.Key,
                            StateOwnershipPolicy.CanonicalizePlayerGameResParameterKey(value.Key),
                            StringComparison.Ordinal) ||
                        StateOwnershipPolicy.ClassifyPlayerGameResParameter(value.Key).Ownership !=
                            StateOwnershipKind.Campaign ||
                        !StateOwnershipPolicy.IsMaterialCampaignProjectionValue(
                            value.Key, value.Value) || !seen.Add(value.Key))
                        return false;
                    frozen.Add(value);
                }

                // Enumeration ends before policy normalization. This rejects
                // aliases, personal/mixed roots and duplicates instead of
                // silently projecting them away as the legacy mixed codec does.
                frozen.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
                StateOwnershipValue[] projection =
                    StateOwnershipPolicy.ProjectPlayerGameResCampaignValues(
                        frozen, includeRegisteredDefaults: true, MaxValueCount);
                if (!IsCanonicalCompleteProjection(projection))
                    return false;
                snapshot = new PlayerCampaignBaselineSnapshot(
                    originSteamId, transportSessionNonce, sequence,
                    campaignRevision, campaignBodyCapacity, projection);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool TryEncode(PlayerCampaignBaselineSnapshot snapshot, out byte[] payload)
        {
            payload = null;
            if (!EnsurePayloadCoverage() || snapshot == null || snapshot.OriginSteamId == 0UL ||
                snapshot.TransportSessionNonce == 0UL || snapshot.Sequence == 0UL ||
                snapshot.CampaignRevision == 0UL)
                return false;

            StateOwnershipValue[] values = snapshot.CopyValues();
            if (!IsCanonicalCompleteProjection(values))
                return false;

            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, StrictUtf8, leaveOpen: true))
                {
                    writer.Write(Magic);
                    writer.Write(Version);
                    writer.Write(snapshot.OriginSteamId);
                    writer.Write(snapshot.TransportSessionNonce);
                writer.Write(snapshot.Sequence);
                writer.Write(snapshot.CampaignRevision);
                writer.Write(snapshot.CampaignBodyCapacity);
                writer.Write((ushort)values.Length);
                    for (int index = 0; index < values.Length; index++)
                    {
                        byte[] key = StrictUtf8.GetBytes(values[index].Key);
                        if (key.Length == 0 || key.Length > MaxKeyBytes)
                            return false;
                        writer.Write((ushort)key.Length);
                        writer.Write(key);
                        writer.Write(values[index].Value);
                    }
                    writer.Flush();
                    if (stream.Length > MaxPayloadBytes)
                        return false;
                    payload = stream.ToArray();
                    return payload.Length == stream.Length;
                }
            }
            catch (Exception)
            {
                payload = null;
                return false;
            }
        }

        public static bool TryDecode(byte[] payload, out PlayerCampaignBaselineSnapshot snapshot)
        {
            snapshot = null;
            if (!EnsurePayloadCoverage() || payload == null || payload.Length < HeaderBytes ||
                payload.Length > MaxPayloadBytes)
                return false;

            // Decode a single owned, bounded frame even when the transport
            // buffer is reused or changed by a caller during parsing.
            byte[] frozenPayload = (byte[])payload.Clone();

            try
            {
                using (var stream = new MemoryStream(frozenPayload, writable: false))
                using (var reader = new BinaryReader(stream, StrictUtf8, leaveOpen: true))
                {
                    byte[] magic = reader.ReadBytes(Magic.Length);
                    if (magic.Length != Magic.Length || !BytesEqual(magic, Magic) ||
                        reader.ReadByte() != Version)
                        return false;

                    ulong origin = reader.ReadUInt64();
                    ulong nonce = reader.ReadUInt64();
                    ulong sequence = reader.ReadUInt64();
                    ulong revision = reader.ReadUInt64();
                    if (origin == 0UL || nonce == 0UL || sequence == 0UL ||
                        revision == 0UL || stream.Length - stream.Position <
                            sizeof(float) + sizeof(ushort))
                        return false;

                    float campaignBodyCapacity = reader.ReadSingle();
                    ushort count = reader.ReadUInt16();
                    if (!IsValidBodyCapacity(campaignBodyCapacity) || count > MaxValueCount)
                        return false;

                    var values = new StateOwnershipValue[count];
                    for (int index = 0; index < count; index++)
                    {
                        if (stream.Length - stream.Position < sizeof(ushort))
                            return false;
                        ushort keyLength = reader.ReadUInt16();
                        if (keyLength == 0 || keyLength > MaxKeyBytes ||
                            stream.Length - stream.Position < keyLength + sizeof(float))
                            return false;
                        byte[] keyBytes = reader.ReadBytes(keyLength);
                        if (keyBytes.Length != keyLength)
                            return false;
                        string key = StrictUtf8.GetString(keyBytes);
                        float value = reader.ReadSingle();
                        values[index] = new StateOwnershipValue(key, value);
                    }

                    if (stream.Position != stream.Length ||
                        !IsCanonicalCompleteProjection(values))
                        return false;

                    snapshot = new PlayerCampaignBaselineSnapshot(
                        origin, nonce, sequence, revision, campaignBodyCapacity, values);
                    return true;
                }
            }
            catch (Exception)
            {
                snapshot = null;
                return false;
            }
        }

        /// <summary>
        /// Checks exact key spelling, ordinal sort order, ownership/value domain,
        /// uniqueness, and registered-default completeness.
        /// </summary>
        public static bool IsCanonicalCompleteProjection(StateOwnershipValue[] values)
        {
            if (values == null || values.Length > MaxValueCount)
                return false;

            string previous = null;
            for (int index = 0; index < values.Length; index++)
            {
                string key = values[index].Key;
                if (string.IsNullOrEmpty(key) ||
                    key.Length > StateOwnershipPolicy.MaxReplicatedKeyLength ||
                    !string.Equals(
                        key,
                        StateOwnershipPolicy.CanonicalizePlayerGameResParameterKey(key),
                        StringComparison.Ordinal) ||
                    StateOwnershipPolicy.ClassifyPlayerGameResParameter(key).Ownership !=
                        StateOwnershipKind.Campaign ||
                    !StateOwnershipPolicy.IsMaterialCampaignProjectionValue(key, values[index].Value) ||
                    (previous != null && string.CompareOrdinal(previous, key) >= 0))
                    return false;
                previous = key;
            }

            try
            {
                StateOwnershipValue[] complete =
                    StateOwnershipPolicy.ProjectPlayerGameResCampaignValues(
                        values, includeRegisteredDefaults: true, MaxValueCount);
                return SameProjection(values, complete);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool SameProjection(
            StateOwnershipValue[] left,
            StateOwnershipValue[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int index = 0; index < left.Length; index++)
            {
                if (!string.Equals(left[index].Key, right[index].Key, StringComparison.Ordinal) ||
                    left[index].Value != right[index].Value)
                    return false;
            }
            return true;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }

        internal static bool IsValidBodyCapacity(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value) &&
            value >= 0f && value <= 1000000000f &&
            (value == 0f || Math.Abs(value) >= 1.17549435E-38f);
    }
}
