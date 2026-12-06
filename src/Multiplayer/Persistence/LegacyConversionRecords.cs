using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The native serializer stores day and raw time separately. Keep this
    /// arithmetic shared with the live original-load capture and its focused
    /// format tests.
    /// </summary>
    internal static class LegacyOriginalSaveClockMath
    {
        internal static bool TryDeriveGameTime(int day, float rawTimeOfDay,
            out float gameTime)
        {
            gameTime = 0f;
            if (float.IsNaN(rawTimeOfDay) || float.IsInfinity(rawTimeOfDay))
                return false;
            float derived = day + (rawTimeOfDay + 1f) / 2f;
            if (float.IsNaN(derived) || float.IsInfinity(derived)) return false;
            gameTime = derived;
            return true;
        }

        internal static bool Matches(float expected, float actual) =>
            BitConverter.ToInt32(BitConverter.GetBytes(expected), 0) ==
            BitConverter.ToInt32(BitConverter.GetBytes(actual), 0);
    }

    internal enum LegacyConversionRecordFailure : byte
    {
        None = 0,
        MissingInput,
        InvalidLength,
        InvalidMagic,
        UnsupportedVersion,
        InvalidChecksum,
        InvalidClaimDigest,
        InvalidHost,
        InvalidPosition,
        InvalidTimestamp,
        InvalidCharacterRecord,
        InvalidReference,
        NonCanonical,
        InvalidReason,
        InvalidNativeWitness
    }

    /// <summary>
    /// The host's character as the live native-import capture produced it, kept
    /// durably so that everything after the capture is a pure function of durable
    /// bytes. A crash after the capture, during or after the first publication,
    /// replays the identical candidate instead of capturing the world a second
    /// time; without this record a second capture would yield a different record,
    /// a different candidate, and a stage the first attempt left behind that the
    /// retry could neither reuse nor replace.
    /// <para>
    /// It is evidence for one conversion only: it names the claim by the SHA-256
    /// of the claim's exact bytes, carries the host's revision-one record capsule
    /// (version-2 capsule, current profile format, no receipts or artifact
    /// projections), the host's position and the UTC time of the capture. It is
    /// not a campaign, a checkpoint or permission to load anything.
    /// </para>
    /// <para>
    /// A capture taken from a load that delivered a native-import witness is
    /// kept together with that witness's canonical frame, in this one record,
    /// so the proof of what was loaded cannot be lost, replaced or written
    /// apart from the capture it belongs to. The frame is inert once stored:
    /// it names the source bytes, owner and seed, and proves no load lifetime.
    /// </para>
    /// </summary>
    internal sealed class LegacyConversionCapture
    {
        private readonly byte[] claimSha256;
        private readonly byte[] capsule;
        private readonly byte[] encoded;
        private readonly LegacyNativeImportWitness nativeWitness;
        private readonly CampaignCharacterOwnerHistory ownerHistory;

        internal LegacyConversionCapture(byte[] claimDigest, ulong hostSteamId,
            float x, float y, float z, long capturedAtTicks, byte[] ownedCapsule,
            byte[] ownedEncoded, LegacyNativeImportWitness decodedNativeWitness = null,
            CampaignCharacterOwnerHistory decodedOwnerHistory = null)
        {
            claimSha256 = claimDigest;
            HostSteamId = hostSteamId;
            X = x;
            Y = y;
            Z = z;
            CapturedAtTicks = capturedAtTicks;
            capsule = ownedCapsule;
            encoded = ownedEncoded;
            nativeWitness = decodedNativeWitness;
            ownerHistory = decodedOwnerHistory;
        }

        internal ulong HostSteamId { get; }
        internal float X { get; }
        internal float Y { get; }
        internal float Z { get; }
        internal long CapturedAtTicks { get; }

        /// <summary>The capture time as a canonical UTC <c>O</c> timestamp (the positions component's form).</summary>
        internal string SavedAtUtc =>
            new DateTime(CapturedAtTicks, DateTimeKind.Utc).ToString(
                "O", System.Globalization.CultureInfo.InvariantCulture);

        internal byte[] GetClaimSha256() => (byte[])claimSha256.Clone();
        internal byte[] GetCapsule() => (byte[])capsule.Clone();
        internal byte[] GetEncodedBytes() => (byte[])encoded.Clone();
        internal CampaignCharacterOwnerHistory OwnerHistory => ownerHistory;

        /// <summary>
        /// The native-import witness this record was kept with, decoded from the
        /// record's own embedded frame; null for the witness-less (version 1)
        /// record. It is the frame's content only: it carries no lifetime, so
        /// <see cref="LegacyNativeImportWitness.IsCurrent"/> is false for it.
        /// </summary>
        internal LegacyNativeImportWitness GetNativeWitness() => nativeWitness;
    }

    /// <summary>
    /// Canonical bytes of a <see cref="LegacyConversionCapture"/>. A capture kept
    /// with its native-import witness is version 2:
    /// <code>
    /// "GKLK" | version 2 | claimSha256 (32) | host (u64) | x, y, z (f32 each)
    /// capturedAtTicks (i64) | capsuleLength (i32) | capsule
    /// witnessLength (u16) | GKNW witness frame | SHA-256 of all preceding bytes
    /// </code>
    /// A capture with no witness is version 1: the same fields up to the capsule,
    /// then the checksum. The version follows from the content, so each capture
    /// has exactly one encoding: version 1 never carries a frame and version 2
    /// always carries one. The embedded frame is decoded by
    /// <see cref="LegacyNativeImportWitnessCodec.TryDecode"/>, must be owned by
    /// the record's host and must report zero mixed-stat residuals with at least
    /// one campaign and one personal field. Whether the frame names a given
    /// claim's source is the reader's question; the codec does not know the claim.
    /// Decoding checks the magic, version and checksum, then every field, and
    /// refuses anything that would not encode back to the same bytes.
    /// </summary>
    internal static class LegacyConversionCaptureCodec
    {
        /// <summary>The record with its native-import witness frame.</summary>
        internal const byte Version = 2;

        /// <summary>The witness-less record: read, and written only when no witness was delivered.</summary>
        internal const byte LegacyVersion = 1;

        internal const int ChecksumBytes = 32;
        private const int WitnessLengthBytes = 2;
        private const int FixedBytes = 4 + 1 + 32 + 8 + 12 + 8 + 4 + ChecksumBytes;
        internal const int MaximumEncodedBytes =
            FixedBytes + CampaignCharacterRecordCodec.MaximumFrameBytes +
            WitnessLengthBytes + LegacyNativeImportWitnessCodec.MaximumEncodedBytes;
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'L', (byte)'K' };

        /// <summary>The witness-less (version 1) record.</summary>
        internal static bool TryCreate(byte[] claimSha256, ulong hostSteamId, float x,
            float y, float z, DateTime capturedAtUtc, byte[] encodedCapsule,
            out LegacyConversionCapture capture, out LegacyConversionRecordFailure failure) =>
            TryCreate(claimSha256, hostSteamId, x, y, z, capturedAtUtc, encodedCapsule, null,
                out capture, out failure);

        /// <summary>
        /// The record of a capture and the witness of the load it was taken from
        /// (version 2), or the witness-less record (version 1) when
        /// <paramref name="nativeWitness"/> is null. Only the witness's canonical
        /// frame is kept; its lifetime is the caller's to check before this call.
        /// </summary>
        internal static bool TryCreate(byte[] claimSha256, ulong hostSteamId, float x,
            float y, float z, DateTime capturedAtUtc, byte[] encodedCapsule,
            LegacyNativeImportWitness nativeWitness,
            out LegacyConversionCapture capture, out LegacyConversionRecordFailure failure)
        {
            capture = null;
            failure = LegacyConversionRecordFailure.InvalidTimestamp;
            if (capturedAtUtc.Kind != DateTimeKind.Utc) return false;
            byte[] witnessFrame = null;
            bool requireOwnerHistory = false;
            if (nativeWitness != null)
            {
                if (!nativeWitness.IsRequiredCurrentEvidence ||
                    !nativeWitness.MatchesClaimDigest(claimSha256) ||
                    !nativeWitness.IsCurrent())
                {
                    failure = LegacyConversionRecordFailure.InvalidNativeWitness;
                    return false;
                }
                requireOwnerHistory = true;
                try { witnessFrame = nativeWitness.GetEncodedBytes(); }
                catch (Exception) { witnessFrame = null; }
                if (witnessFrame == null)
                {
                    failure = LegacyConversionRecordFailure.InvalidNativeWitness;
                    return false;
                }
            }
            return TryCreate(claimSha256, hostSteamId, x, y, z, capturedAtUtc.Ticks,
                encodedCapsule, witnessFrame, requireOwnerHistory,
                out capture, out failure);
        }

        private static bool TryCreate(byte[] claimSha256, ulong hostSteamId, float x,
            float y, float z, long capturedAtTicks, byte[] encodedCapsule, byte[] witnessFrame,
            bool requireOwnerHistory,
            out LegacyConversionCapture capture, out LegacyConversionRecordFailure failure)
        {
            capture = null;
            if (!Validate(claimSha256, hostSteamId, x, y, z, capturedAtTicks,
                    encodedCapsule, requireOwnerHistory,
                    out CampaignCharacterRecordFrame characterFrame, out failure))
                return false;
            LegacyNativeImportWitness witness = null;
            if (witnessFrame != null && !TryAdmitWitnessFrame(witnessFrame, claimSha256,
                    hostSteamId, out witness))
            {
                failure = LegacyConversionRecordFailure.InvalidNativeWitness;
                return false;
            }
            byte[] bytes = Encode(claimSha256, hostSteamId, x, y, z, capturedAtTicks,
                encodedCapsule, witnessFrame);
            capture = new LegacyConversionCapture((byte[])claimSha256.Clone(), hostSteamId,
                x, y, z, capturedAtTicks, (byte[])encodedCapsule.Clone(), bytes,
                witness, characterFrame.OwnerHistory);
            failure = LegacyConversionRecordFailure.None;
            return true;
        }

        // The frame a record may carry: canonical GKNW bytes, owned by the record's host, that
        // report what a conversion needs (no mixed-stat residual, and both kinds of field found).
        private static bool TryAdmitWitnessFrame(byte[] frame, byte[] claimSha256,
            ulong hostSteamId,
            out LegacyNativeImportWitness witness)
        {
            witness = null;
            if (frame.Length < 1 || frame.Length > LegacyNativeImportWitnessCodec.MaximumEncodedBytes)
                return false;
            if (!LegacyNativeImportWitnessCodec.TryDecode(frame, out LegacyNativeImportWitness decoded, out _) ||
                decoded == null || decoded.LocalOwner != hostSteamId ||
                decoded.FieldOwnership == null || decoded.FieldOwnership.ResidualFields != 0 ||
                decoded.FieldOwnership.CampaignFields < 1 || decoded.FieldOwnership.PersonalFields < 1)
                return false;
            if (!decoded.TryBindClaimDigest(claimSha256, out witness)) return false;
            return true;
        }

        internal static bool TryDecode(byte[] bytes, out LegacyConversionCapture capture,
            out LegacyConversionRecordFailure failure)
        {
            capture = null;
            if (bytes == null || bytes.Length == 0)
            {
                failure = LegacyConversionRecordFailure.MissingInput;
                return false;
            }
            if (bytes.Length < FixedBytes + 1 || bytes.Length > MaximumEncodedBytes)
            {
                failure = LegacyConversionRecordFailure.InvalidLength;
                return false;
            }
            byte[] frozen = (byte[])bytes.Clone();
            for (int i = 0; i < Magic.Length; i++)
                if (frozen[i] != Magic[i])
                {
                    failure = LegacyConversionRecordFailure.InvalidMagic;
                    return false;
                }
            byte version = frozen[Magic.Length];
            if (version != Version && version != LegacyVersion)
            {
                failure = LegacyConversionRecordFailure.UnsupportedVersion;
                return false;
            }
            if (!ChecksumMatches(frozen))
            {
                failure = LegacyConversionRecordFailure.InvalidChecksum;
                return false;
            }

            int offset = Magic.Length + 1;
            byte[] claimDigest = Slice(frozen, ref offset, 32);
            ulong host = ReadUInt64(frozen, ref offset);
            float x = ReadSingle(frozen, ref offset);
            float y = ReadSingle(frozen, ref offset);
            float z = ReadSingle(frozen, ref offset);
            long ticks = unchecked((long)ReadUInt64(frozen, ref offset));
            int capsuleLength = unchecked((int)ReadUInt32(frozen, ref offset));
            // What lies between the fixed fields and the checksum: the capsule alone (version 1),
            // or the capsule, the frame's length and the frame (version 2). Nothing else fits.
            int variableBytes = frozen.Length - FixedBytes;
            failure = LegacyConversionRecordFailure.InvalidLength;
            if (capsuleLength < 1 || capsuleLength > CampaignCharacterRecordCodec.MaximumFrameBytes ||
                variableBytes < capsuleLength)
                return false;
            int witnessLength = 0;
            if (version == LegacyVersion)
            {
                if (variableBytes != capsuleLength) return false;
            }
            else
            {
                if (variableBytes - capsuleLength < WitnessLengthBytes + 1) return false;
                int lengthOffset = offset + capsuleLength;
                witnessLength = frozen[lengthOffset] | (frozen[lengthOffset + 1] << 8);
                if (witnessLength < 1 || witnessLength > LegacyNativeImportWitnessCodec.MaximumEncodedBytes ||
                    variableBytes - capsuleLength - WitnessLengthBytes != witnessLength)
                    return false;
            }
            byte[] capsule = Slice(frozen, ref offset, capsuleLength);
            byte[] witnessFrame = null;
            if (version == Version)
            {
                offset += WitnessLengthBytes;
                witnessFrame = Slice(frozen, ref offset, witnessLength);
            }

            if (!TryCreate(claimDigest, host, x, y, z, ticks, capsule,
                    witnessFrame, requireOwnerHistory: false,
                    out capture, out failure))
                return false;
            if (!SameBytes(capture.GetEncodedBytes(), frozen))
            {
                capture = null;
                failure = LegacyConversionRecordFailure.NonCanonical;
                return false;
            }
            return true;
        }

        private static bool Validate(byte[] claimSha256, ulong hostSteamId, float x, float y,
            float z, long capturedAtTicks, byte[] encodedCapsule,
            bool requireOwnerHistory,
            out CampaignCharacterRecordFrame characterFrame,
            out LegacyConversionRecordFailure failure)
        {
            characterFrame = null;
            failure = LegacyConversionRecordFailure.InvalidClaimDigest;
            if (!IsDigest(claimSha256)) return false;
            failure = LegacyConversionRecordFailure.InvalidHost;
            if (hostSteamId == 0UL) return false;
            failure = LegacyConversionRecordFailure.InvalidPosition;
            if (!IsPosition(x) || !IsPosition(y) || !IsPosition(z)) return false;
            failure = LegacyConversionRecordFailure.InvalidTimestamp;
            if (capturedAtTicks <= 0L || capturedAtTicks > DateTime.MaxValue.Ticks) return false;
            failure = LegacyConversionRecordFailure.InvalidCharacterRecord;
            if (encodedCapsule == null || encodedCapsule.Length == 0 ||
                encodedCapsule.Length > CampaignCharacterRecordCodec.MaximumFrameBytes)
                return false;
            if (!CampaignCharacterRecordCodec.TryDecodeOpaque(encodedCapsule,
                    out CampaignCharacterRecordFrame frame, out _) || frame == null ||
                !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(frame.EncodingVersion) ||
                frame.SteamId != hostSteamId || frame.CharacterRevision != 1UL ||
                !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(frame.ProfileFormatVersion) ||
                frame.GrantReceipts == null || frame.GrantReceipts.Count != 0 ||
                frame.ArtifactProjections == null || frame.ArtifactProjections.Count != 0)
                return false;
            CampaignCharacterOwnerHistory history = frame.OwnerHistory;
            if (frame.EncodingVersion == CampaignCharacterRecordCodec.CapsuleV3Version)
            {
                if (history == null || history.OwnerSteamId != hostSteamId ||
                    !LegacyConversionRecordBytes.SameBytes(
                        history.GetOriginClaimSha256(), claimSha256))
                    return false;
            }
            else if (history != null || requireOwnerHistory)
                return false;
            if (requireOwnerHistory && history == null) return false;
            characterFrame = frame;
            failure = LegacyConversionRecordFailure.None;
            return true;
        }

        private static byte[] Encode(byte[] claimSha256, ulong hostSteamId, float x, float y,
            float z, long capturedAtTicks, byte[] encodedCapsule, byte[] witnessFrame)
        {
            using (var body = new MemoryStream())
            using (var writer = new BinaryWriter(body, Encoding.UTF8, true))
            {
                writer.Write(Magic);
                writer.Write(witnessFrame == null ? LegacyVersion : Version);
                writer.Write(claimSha256);
                writer.Write(hostSteamId);
                writer.Write(BitConverter.ToInt32(BitConverter.GetBytes(x), 0));
                writer.Write(BitConverter.ToInt32(BitConverter.GetBytes(y), 0));
                writer.Write(BitConverter.ToInt32(BitConverter.GetBytes(z), 0));
                writer.Write(capturedAtTicks);
                writer.Write(encodedCapsule.Length);
                writer.Write(encodedCapsule);
                if (witnessFrame != null)
                {
                    writer.Write((ushort)witnessFrame.Length);
                    writer.Write(witnessFrame);
                }
                writer.Flush();
                return LegacyConversionRecordBytes.AppendChecksum(body.ToArray());
            }
        }

        private static bool IsPosition(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value) &&
            value >= -CheckpointCharacterPositionsCodec.MaximumPositionMagnitude &&
            value <= CheckpointCharacterPositionsCodec.MaximumPositionMagnitude;

        private static bool IsDigest(byte[] value) => LegacyConversionRecordBytes.IsDigest(value);
        private static bool ChecksumMatches(byte[] value) => LegacyConversionRecordBytes.ChecksumMatches(value);
        private static bool SameBytes(byte[] a, byte[] b) => LegacyConversionRecordBytes.SameBytes(a, b);

        private static byte[] Slice(byte[] source, ref int offset, int count)
        {
            var value = new byte[count];
            Buffer.BlockCopy(source, offset, value, 0, count);
            offset += count;
            return value;
        }

        private static uint ReadUInt32(byte[] source, ref int offset)
        {
            uint value = 0;
            for (int shift = 0; shift < 32; shift += 8) value |= (uint)source[offset++] << shift;
            return value;
        }

        private static ulong ReadUInt64(byte[] source, ref int offset)
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 8) value |= (ulong)source[offset++] << shift;
            return value;
        }

        private static float ReadSingle(byte[] source, ref int offset) =>
            BitConverter.ToSingle(BitConverter.GetBytes(unchecked((int)ReadUInt32(source, ref offset))), 0);
    }

    /// <summary>
    /// The outcome record of a finished conversion: the claim's exact digest and
    /// the revision-two reference the conversion published. It is a separate
    /// append, written once, after the typed slot was materialized; the claim
    /// itself is never rewritten. A claim without this record is a conversion in
    /// progress.
    /// </summary>
    internal sealed class LegacyConversionDone
    {
        private readonly byte[] claimSha256;
        private readonly byte[] encoded;

        internal LegacyConversionDone(byte[] claimDigest, CampaignRevisionReference head,
            byte[] ownedEncoded)
        {
            claimSha256 = claimDigest;
            Head = head;
            encoded = ownedEncoded;
        }

        /// <summary>The conversion's second publication (revision two of its campaign).</summary>
        internal CampaignRevisionReference Head { get; }

        internal byte[] GetClaimSha256() => (byte[])claimSha256.Clone();
        internal byte[] GetEncodedBytes() => (byte[])encoded.Clone();
    }

    /// <summary>
    /// Canonical bytes of a <see cref="LegacyConversionDone"/>:
    /// <code>"GKLD" | version 1 | claimSha256 (32) | head reference (61) | SHA-256 of all preceding bytes</code>
    /// </summary>
    internal static class LegacyConversionDoneCodec
    {
        internal const byte Version = 1;
        internal const int EncodedBytes = 4 + 1 + 32 + CampaignLineageCodec.ReferenceSize +
            LegacyConversionCaptureCodec.ChecksumBytes;
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'L', (byte)'D' };

        internal static bool TryCreate(byte[] claimSha256, CampaignRevisionReference head,
            out LegacyConversionDone done, out LegacyConversionRecordFailure failure)
        {
            done = null;
            failure = LegacyConversionRecordFailure.InvalidClaimDigest;
            if (!LegacyConversionRecordBytes.IsDigest(claimSha256)) return false;
            failure = LegacyConversionRecordFailure.InvalidReference;
            if (head == null || head.Revision != 2UL ||
                !CampaignLineageCodec.TryEncodeReference(head, out byte[] reference, out _))
                return false;
            using (var body = new MemoryStream())
            using (var writer = new BinaryWriter(body, Encoding.UTF8, true))
            {
                writer.Write(Magic);
                writer.Write(Version);
                writer.Write(claimSha256);
                writer.Write(reference);
                writer.Flush();
                done = new LegacyConversionDone((byte[])claimSha256.Clone(), head,
                    LegacyConversionRecordBytes.AppendChecksum(body.ToArray()));
            }
            failure = LegacyConversionRecordFailure.None;
            return true;
        }

        internal static bool TryDecode(byte[] bytes, out LegacyConversionDone done,
            out LegacyConversionRecordFailure failure)
        {
            done = null;
            if (bytes == null || bytes.Length == 0)
            {
                failure = LegacyConversionRecordFailure.MissingInput;
                return false;
            }
            if (bytes.Length != EncodedBytes)
            {
                failure = LegacyConversionRecordFailure.InvalidLength;
                return false;
            }
            byte[] frozen = (byte[])bytes.Clone();
            for (int i = 0; i < Magic.Length; i++)
                if (frozen[i] != Magic[i])
                {
                    failure = LegacyConversionRecordFailure.InvalidMagic;
                    return false;
                }
            if (frozen[Magic.Length] != Version)
            {
                failure = LegacyConversionRecordFailure.UnsupportedVersion;
                return false;
            }
            if (!LegacyConversionRecordBytes.ChecksumMatches(frozen))
            {
                failure = LegacyConversionRecordFailure.InvalidChecksum;
                return false;
            }
            var claimDigest = new byte[32];
            Buffer.BlockCopy(frozen, Magic.Length + 1, claimDigest, 0, 32);
            var referenceBytes = new byte[CampaignLineageCodec.ReferenceSize];
            Buffer.BlockCopy(frozen, Magic.Length + 1 + 32, referenceBytes, 0, referenceBytes.Length);
            if (!CampaignLineageCodec.TryDecodeReference(referenceBytes,
                    out CampaignRevisionReference head, out _))
            {
                failure = LegacyConversionRecordFailure.InvalidReference;
                return false;
            }
            if (!TryCreate(claimDigest, head, out done, out failure)) return false;
            if (!LegacyConversionRecordBytes.SameBytes(done.GetEncodedBytes(), frozen))
            {
                done = null;
                failure = LegacyConversionRecordFailure.NonCanonical;
                return false;
            }
            return true;
        }
    }

    internal static class LegacyConversionRecordBytes
    {
        internal static byte[] AppendChecksum(byte[] payload)
        {
            byte[] checksum = LegacySlotEvidence.Sha256(payload);
            var complete = new byte[payload.Length + checksum.Length];
            Buffer.BlockCopy(payload, 0, complete, 0, payload.Length);
            Buffer.BlockCopy(checksum, 0, complete, payload.Length, checksum.Length);
            return complete;
        }

        internal static bool ChecksumMatches(byte[] complete)
        {
            if (complete == null || complete.Length <= LegacyConversionCaptureCodec.ChecksumBytes)
                return false;
            int payloadLength = complete.Length - LegacyConversionCaptureCodec.ChecksumBytes;
            var payload = new byte[payloadLength];
            Buffer.BlockCopy(complete, 0, payload, 0, payloadLength);
            byte[] expected = LegacySlotEvidence.Sha256(payload);
            int difference = 0;
            for (int i = 0; i < expected.Length; i++)
                difference |= expected[i] ^ complete[payloadLength + i];
            return difference == 0;
        }

        internal static bool IsDigest(byte[] value)
        {
            if (value == null || value.Length != 32) return false;
            for (int i = 0; i < value.Length; i++)
                if (value[i] != 0) return true;
            return false;
        }

        internal static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
