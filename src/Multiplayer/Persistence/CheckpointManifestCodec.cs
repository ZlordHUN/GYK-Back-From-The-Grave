using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Canonical, bounded checkpoint inventory framing. The external revision
    /// reference hashes this complete frame; there is no self-hash inside it.
    /// Encoding or decoding does not prove content availability, schema validity,
    /// authority, or durable checkpoint publication.
    /// </summary>
    public static class CheckpointManifestCodec
    {
        public const byte Version = 1;
        public const byte HistoryVersion = 2;
        public const byte BootstrapVersion = 3;
        /// <summary>
        /// WP-11 S2: the history segment, an optional bootstrap purpose behind a presence
        /// byte, and the canonical native root-member digest set. New checkpoints use it.
        /// </summary>
        public const byte RootDigestVersion = 4;
        public const int BlobBodyBytes = 42;
        public const int CharacterBodyBytes = 58;
        public const int MaxPayloadBytes = 8192;
        public const int BootstrapPurposeFixedBytes = 26;

        private const int HeaderBytes = 7;
        private const int GlobalBlobCount = 5;

        public static bool TryEncode(CheckpointManifest manifest, out byte[] payload,
            out CheckpointManifestFailure failure)
        {
            payload = null;
            if (manifest == null)
            {
                failure = CheckpointManifestFailure.MissingManifest;
                return false;
            }
            try
            {
                int characterCount = manifest.CharacterCount;
                int activeCount = manifest.ActivePlayerCount;
                if (manifest.EncodingVersion != Version && manifest.EncodingVersion != HistoryVersion &&
                    manifest.EncodingVersion != BootstrapVersion &&
                    manifest.EncodingVersion != RootDigestVersion)
                {
                    failure = CheckpointManifestFailure.UnsupportedVersion;
                    return false;
                }
                if (!ValidateCounts(characterCount, activeCount, out failure)) return false;
                if (!CampaignLineageCodec.TryEncode(manifest.Lineage, out byte[] lineage,
                        out _))
                {
                    failure = CheckpointManifestFailure.InvalidLineage;
                    return false;
                }
                int historyBytes = 0;
                int bootstrapPurposeBytes = 0;
                int presenceBytes = 0;
                int digestBytes = 0;
                bool rootDigestFrame = manifest.EncodingVersion == RootDigestVersion;
                if (manifest.HasHistory)
                {
                    if (manifest.HistoryFrontier == null ||
                        manifest.HistoryFrontier.PeakCount > CheckpointHistoryFrontier.MaximumPeakCount)
                    {
                        failure = CheckpointManifestFailure.InvalidHistory;
                        return false;
                    }
                    historyBytes = 9 + manifest.HistoryFrontier.PeakCount * 33;
                }
                if (manifest.EncodingVersion == BootstrapVersion || (rootDigestFrame &&
                        manifest.BootstrapPurpose != null))
                {
                    if (manifest.BootstrapPurpose == null ||
                        manifest.BootstrapPurpose.AcceptedRosterCount < 1 ||
                        manifest.BootstrapPurpose.AcceptedRosterCount > CheckpointManifest.MaxActivePlayers)
                    {
                        failure = CheckpointManifestFailure.InvalidBootstrapPurpose;
                        return false;
                    }
                    bootstrapPurposeBytes = BootstrapPurposeFixedBytes +
                        manifest.BootstrapPurpose.AcceptedRosterCount * 8;
                }
                else if (manifest.BootstrapPurpose != null)
                {
                    failure = CheckpointManifestFailure.InvalidBootstrapPurpose;
                    return false;
                }
                if (rootDigestFrame)
                {
                    presenceBytes = 1;
                    if (manifest.RootMemberDigests == null)
                    {
                        failure = CheckpointManifestFailure.InvalidRootDigests;
                        return false;
                    }
                    digestBytes = 1;
                    for (int i = 0; i < manifest.RootMemberDigests.Count; i++)
                        digestBytes += 1 + manifest.RootMemberDigests.GetName(i).Length +
                            CheckpointRootDigestSet.DigestBytes;
                }
                else if (manifest.RootMemberDigests != null)
                {
                    failure = CheckpointManifestFailure.InvalidRootDigests;
                    return false;
                }
                int length = HeaderBytes + lineage.Length + historyBytes + presenceBytes +
                    bootstrapPurposeBytes + digestBytes + GlobalBlobCount * BlobBodyBytes +
                    1 + activeCount * 8 + 2 + characterCount * CharacterBodyBytes;
                if (length > MaxPayloadBytes)
                {
                    failure = CheckpointManifestFailure.OversizedManifest;
                    return false;
                }

                // The model owns immutable references. Revalidate the complete
                // inventory, rather than emitting a partial set of components.
                var characters = new CheckpointCharacterReference[characterCount];
                var roster = new ulong[activeCount];
                for (int i = 0; i < characterCount; i++) characters[i] = manifest.GetCharacter(i);
                for (int i = 0; i < activeCount; i++) roster[i] = manifest.GetActivePlayer(i);
                CheckpointManifest candidate;
                if (manifest.EncodingVersion == Version)
                {
                    if (!CheckpointManifest.TryCreate(manifest.Lineage, manifest.NativeData,
                            manifest.NativeInfo, manifest.NativePositions, manifest.GrantLedger,
                            manifest.MutationReceipts, characters, roster,
                            out candidate, out failure)) return false;
                }
                else if (manifest.EncodingVersion == HistoryVersion)
                {
                    var peaks = new CheckpointHistoryNode[manifest.HistoryFrontier.PeakCount];
                    for (int i = 0; i < peaks.Length; i++) peaks[i] = manifest.HistoryFrontier.GetPeak(i);
                    if (!CheckpointManifest.TryCreateWithHistory(manifest.Lineage,
                            manifest.NativeData, manifest.NativeInfo, manifest.NativePositions,
                            manifest.GrantLedger, manifest.MutationReceipts, characters, roster,
                            manifest.HistoryStartRevision, peaks, out candidate, out failure)) return false;
                }
                else if (rootDigestFrame)
                {
                    var peaks = new CheckpointHistoryNode[manifest.HistoryFrontier.PeakCount];
                    for (int i = 0; i < peaks.Length; i++) peaks[i] = manifest.HistoryFrontier.GetPeak(i);
                    if (!CheckpointManifest.TryCreateWithRootDigests(manifest.Lineage,
                            manifest.NativeData, manifest.NativeInfo, manifest.NativePositions,
                            manifest.GrantLedger, manifest.MutationReceipts, characters, roster,
                            manifest.HistoryStartRevision, peaks, manifest.BootstrapPurpose,
                            manifest.RootMemberDigests, out candidate, out failure)) return false;
                }
                else
                {
                    var peaks = new CheckpointHistoryNode[manifest.HistoryFrontier.PeakCount];
                    for (int i = 0; i < peaks.Length; i++) peaks[i] = manifest.HistoryFrontier.GetPeak(i);
                    if (!CheckpointManifest.TryCreateWithBootstrapPurpose(manifest.Lineage,
                            manifest.NativeData, manifest.NativeInfo, manifest.NativePositions,
                            manifest.GrantLedger, manifest.MutationReceipts, characters, roster,
                            manifest.HistoryStartRevision, peaks, manifest.BootstrapPurpose,
                            out candidate, out failure)) return false;
                }

                var encoded = new byte[length];
                encoded[0] = (byte)'G';
                encoded[1] = (byte)'K';
                encoded[2] = (byte)'C';
                encoded[3] = (byte)'M';
                encoded[4] = candidate.EncodingVersion;
                int offset = 5;
                WriteUInt16(encoded, ref offset, (ushort)lineage.Length);
                Buffer.BlockCopy(lineage, 0, encoded, offset, lineage.Length);
                offset += lineage.Length;
                if (candidate.HasHistory)
                {
                    WriteUInt64(encoded, ref offset, candidate.HistoryStartRevision);
                    encoded[offset++] = (byte)candidate.HistoryFrontier.PeakCount;
                    for (int i = 0; i < candidate.HistoryFrontier.PeakCount; i++)
                    {
                        CheckpointHistoryNode peak = candidate.HistoryFrontier.GetPeak(i);
                        encoded[offset++] = peak.Height;
                        byte[] hash = peak.GetHash();
                        Buffer.BlockCopy(hash, 0, encoded, offset, hash.Length);
                        offset += hash.Length;
                    }
                }
                if (candidate.EncodingVersion == BootstrapVersion)
                    WriteBootstrapPurpose(encoded, ref offset, candidate.BootstrapPurpose);
                if (candidate.EncodingVersion == RootDigestVersion)
                {
                    encoded[offset++] = (byte)(candidate.BootstrapPurpose != null ? 1 : 0);
                    if (candidate.BootstrapPurpose != null)
                        WriteBootstrapPurpose(encoded, ref offset, candidate.BootstrapPurpose);
                    WriteRootMemberDigests(encoded, ref offset, candidate.RootMemberDigests);
                }
                WriteBlob(encoded, ref offset, candidate.NativeData);
                WriteBlob(encoded, ref offset, candidate.NativeInfo);
                WriteBlob(encoded, ref offset, candidate.NativePositions);
                WriteBlob(encoded, ref offset, candidate.GrantLedger);
                WriteBlob(encoded, ref offset, candidate.MutationReceipts);
                encoded[offset++] = (byte)activeCount;
                for (int i = 0; i < activeCount; i++)
                    WriteUInt64(encoded, ref offset, candidate.GetActivePlayer(i));
                WriteUInt16(encoded, ref offset, (ushort)characterCount);
                for (int i = 0; i < characterCount; i++)
                {
                    CheckpointCharacterReference character = candidate.GetCharacter(i);
                    WriteUInt64(encoded, ref offset, character.SteamId);
                    WriteUInt64(encoded, ref offset, character.Revision);
                    WriteBlob(encoded, ref offset, character.State);
                }
                if (offset != encoded.Length)
                {
                    failure = CheckpointManifestFailure.MalformedPayload;
                    return false;
                }
                payload = encoded;
                failure = CheckpointManifestFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointManifestFailure.MalformedPayload;
                return false;
            }
        }

        public static bool TryDecode(byte[] payload, out CheckpointManifest manifest,
            out CheckpointManifestFailure failure)
        {
            manifest = null;
            failure = CheckpointManifestFailure.MalformedPayload;
            try
            {
                // No untrusted count controls an allocation until the complete
                // fixed-width frame has passed bounds and ordering checks.
                if (!ValidateFrame(payload, out _, out _, out _, out _, out failure)) return false;
                byte[] candidate = (byte[])payload.Clone();
                // All parsing uses this private copy. Repeat the checks in case
                // the caller changed bytes while the frame was being captured.
                if (!ValidateFrame(candidate, out byte frameVersion, out int lineageLength,
                        out int activeCount, out int characterCount, out failure)) return false;

                var lineageBytes = new byte[lineageLength];
                Buffer.BlockCopy(candidate, HeaderBytes, lineageBytes, 0, lineageLength);
                if (!CampaignLineageCodec.TryDecode(lineageBytes, out CampaignLineage lineage,
                        out _))
                {
                    failure = CheckpointManifestFailure.InvalidLineage;
                    return false;
                }
                int offset = HeaderBytes + lineageLength;
                ulong historyStartRevision = 0;
                CheckpointHistoryNode[] historyPeaks = null;
                if (frameVersion == HistoryVersion || frameVersion == BootstrapVersion ||
                    frameVersion == RootDigestVersion)
                {
                    historyStartRevision = ReadUInt64(candidate, ref offset);
                    int peakCount = candidate[offset++];
                    historyPeaks = new CheckpointHistoryNode[peakCount];
                    for (int i = 0; i < peakCount; i++)
                    {
                        byte height = candidate[offset++];
                        var hash = new byte[32];
                        Buffer.BlockCopy(candidate, offset, hash, 0, hash.Length);
                        offset += hash.Length;
                        if (!CheckpointHistoryNode.TryCreate(height, hash, out historyPeaks[i], out _))
                        {
                            failure = CheckpointManifestFailure.InvalidHistory;
                            return false;
                        }
                    }
                }
                CheckpointBootstrapPurpose bootstrapPurpose = null;
                // Version 4 carries the purpose behind a presence byte that the frame
                // validation has already bounded to 0 or 1.
                bool hasPurpose = frameVersion == BootstrapVersion;
                if (frameVersion == RootDigestVersion) hasPurpose = candidate[offset++] == 1;
                if (hasPurpose)
                {
                    CheckpointBootstrapPhase phase = (CheckpointBootstrapPhase)candidate[offset++];
                    var bootstrapIdBytes = new byte[16];
                    bootstrapIdBytes[3] = candidate[offset++];
                    bootstrapIdBytes[2] = candidate[offset++];
                    bootstrapIdBytes[1] = candidate[offset++];
                    bootstrapIdBytes[0] = candidate[offset++];
                    bootstrapIdBytes[5] = candidate[offset++];
                    bootstrapIdBytes[4] = candidate[offset++];
                    bootstrapIdBytes[7] = candidate[offset++];
                    bootstrapIdBytes[6] = candidate[offset++];
                    for (int i = 8; i < bootstrapIdBytes.Length; i++)
                        bootstrapIdBytes[i] = candidate[offset++];
                    Guid bootstrapId = new Guid(bootstrapIdBytes);
                    ulong hostSteamId = ReadUInt64(candidate, ref offset);
                    int acceptedCount = candidate[offset++];
                    var acceptedRoster = new ulong[acceptedCount];
                    for (int i = 0; i < acceptedCount; i++)
                        acceptedRoster[i] = ReadUInt64(candidate, ref offset);
                    if (!CheckpointBootstrapPurpose.TryCreate(phase, bootstrapId,
                            hostSteamId, acceptedRoster, out bootstrapPurpose, out failure))
                        return false;
                }
                CheckpointRootDigestSet rootDigests = null;
                if (frameVersion == RootDigestVersion)
                {
                    int digestCount = candidate[offset++];
                    var members = new KeyValuePair<string, byte[]>[digestCount];
                    for (int i = 0; i < digestCount; i++)
                    {
                        int nameLength = candidate[offset++];
                        string name = Encoding.ASCII.GetString(candidate, offset, nameLength);
                        offset += nameLength;
                        var digest = new byte[CheckpointRootDigestSet.DigestBytes];
                        Buffer.BlockCopy(candidate, offset, digest, 0, digest.Length);
                        offset += digest.Length;
                        members[i] = new KeyValuePair<string, byte[]>(name, digest);
                    }
                    if (!CheckpointRootDigestSet.TryCreateCanonical(members, out rootDigests,
                            out _))
                    {
                        failure = CheckpointManifestFailure.InvalidRootDigests;
                        return false;
                    }
                }
                if (!ReadBlob(candidate, ref offset, out CheckpointBlobReference nativeData, out failure) ||
                    !ReadBlob(candidate, ref offset, out CheckpointBlobReference nativeInfo, out failure) ||
                    !ReadBlob(candidate, ref offset, out CheckpointBlobReference nativePositions, out failure) ||
                    !ReadBlob(candidate, ref offset, out CheckpointBlobReference grantLedger, out failure) ||
                    !ReadBlob(candidate, ref offset, out CheckpointBlobReference mutationReceipts, out failure))
                    return false;

                offset++; // The active count was validated against the entire frozen frame.
                var roster = new ulong[activeCount];
                for (int i = 0; i < activeCount; i++) roster[i] = ReadUInt64(candidate, ref offset);
                offset += 2; // Likewise the character count.
                var characters = new CheckpointCharacterReference[characterCount];
                for (int i = 0; i < characterCount; i++)
                {
                    ulong steamId = ReadUInt64(candidate, ref offset);
                    ulong revision = ReadUInt64(candidate, ref offset);
                    if (!ReadBlob(candidate, ref offset, out CheckpointBlobReference state, out failure) ||
                        !CheckpointCharacterReference.TryCreate(steamId, revision, state,
                            out characters[i], out failure)) return false;
                }
                if (offset != candidate.Length)
                {
                    failure = CheckpointManifestFailure.TrailingData;
                    return false;
                }
                if (frameVersion == Version)
                    return CheckpointManifest.TryCreate(lineage, nativeData, nativeInfo,
                        nativePositions, grantLedger, mutationReceipts, characters, roster,
                        out manifest, out failure);
                if (frameVersion == RootDigestVersion)
                    return CheckpointManifest.TryCreateWithRootDigests(lineage, nativeData,
                        nativeInfo, nativePositions, grantLedger, mutationReceipts, characters,
                        roster, historyStartRevision, historyPeaks, bootstrapPurpose,
                        rootDigests, out manifest, out failure);
                if (frameVersion == HistoryVersion)
                    return CheckpointManifest.TryCreateWithHistory(lineage, nativeData, nativeInfo,
                        nativePositions, grantLedger, mutationReceipts, characters, roster,
                        historyStartRevision, historyPeaks, out manifest, out failure);
                return CheckpointManifest.TryCreateWithBootstrapPurpose(lineage, nativeData,
                    nativeInfo, nativePositions, grantLedger, mutationReceipts, characters,
                    roster, historyStartRevision, historyPeaks, bootstrapPurpose,
                    out manifest, out failure);
            }
            catch (Exception)
            {
                manifest = null;
                failure = CheckpointManifestFailure.MalformedPayload;
                return false;
            }
        }

        public static bool TryGetReference(CheckpointManifest manifest,
            out CampaignRevisionReference reference, out CheckpointManifestFailure failure)
        {
            reference = null;
            if (!TryEncode(manifest, out byte[] payload, out failure)) return false;
            try
            {
                byte[] hash;
                using (SHA256 algorithm = SHA256.Create()) hash = algorithm.ComputeHash(payload);
                if (!CampaignRevisionReference.TryCreate(manifest.Lineage.CampaignId,
                        manifest.Lineage.Revision, hash, out reference,
                        out CampaignLineageFailure referenceFailure))
                {
                    failure = referenceFailure == CampaignLineageFailure.InvalidManifestHash
                        ? CheckpointManifestFailure.InvalidHash : CheckpointManifestFailure.InvalidLineage;
                    return false;
                }
                failure = CheckpointManifestFailure.None;
                return true;
            }
            catch (Exception)
            {
                reference = null;
                failure = CheckpointManifestFailure.InvalidHash;
                return false;
            }
        }

        private static bool ValidateFrame(byte[] payload, out byte frameVersion,
            out int lineageLength, out int activeCount, out int characterCount,
            out CheckpointManifestFailure failure)
        {
            frameVersion = 0;
            lineageLength = 0;
            activeCount = 0;
            characterCount = 0;
            failure = CheckpointManifestFailure.MalformedPayload;
            if (payload == null) return false;
            if (payload.Length > MaxPayloadBytes)
            {
                failure = CheckpointManifestFailure.OversizedManifest;
                return false;
            }
            if (payload.Length < HeaderBytes || payload[0] != (byte)'G' || payload[1] != (byte)'K' ||
                payload[2] != (byte)'C' || payload[3] != (byte)'M') return false;
            frameVersion = payload[4];
            if (frameVersion != Version && frameVersion != HistoryVersion &&
                frameVersion != BootstrapVersion && frameVersion != RootDigestVersion)
            {
                failure = CheckpointManifestFailure.UnsupportedVersion;
                return false;
            }
            int offset = 5;
            lineageLength = ReadUInt16(payload, ref offset);
            if (lineageLength != CampaignLineageCodec.LineageHeaderSize &&
                lineageLength != CampaignLineageCodec.MaxLineageSize)
            {
                failure = CheckpointManifestFailure.InvalidLineage;
                return false;
            }
            offset += lineageLength;
            if (frameVersion == HistoryVersion || frameVersion == BootstrapVersion ||
                frameVersion == RootDigestVersion)
            {
                if (payload.Length < offset + 9)
                {
                    failure = CheckpointManifestFailure.InvalidHistory;
                    return false;
                }
                offset += 8;
                int peakCount = payload[offset++];
                if (peakCount > CheckpointHistoryFrontier.MaximumPeakCount)
                {
                    failure = CheckpointManifestFailure.InvalidHistory;
                    return false;
                }
                int historyBytes = peakCount * 33;
                if (payload.Length < offset + historyBytes)
                {
                    failure = CheckpointManifestFailure.InvalidHistory;
                    return false;
                }
                offset += historyBytes;
            }
            if (frameVersion == BootstrapVersion)
            {
                if (!TryValidateBootstrapPurpose(payload, ref offset, out failure)) return false;
            }
            if (frameVersion == RootDigestVersion)
            {
                if (payload.Length <= offset)
                {
                    failure = CheckpointManifestFailure.InvalidBootstrapPurpose;
                    return false;
                }
                byte present = payload[offset++];
                if (present == 1)
                {
                    if (!TryValidateBootstrapPurpose(payload, ref offset, out failure)) return false;
                }
                else if (present != 0)
                {
                    failure = CheckpointManifestFailure.InvalidBootstrapPurpose;
                    return false;
                }
                if (!TryValidateRootMemberDigests(payload, ref offset, out failure)) return false;
            }
            offset += GlobalBlobCount * BlobBodyBytes;
            if (payload.Length <= offset) return false;
            activeCount = payload[offset++];
            if (activeCount < 1 || activeCount > CheckpointManifest.MaxActivePlayers)
            {
                failure = CheckpointManifestFailure.InvalidRoster;
                return false;
            }
            if (payload.Length < offset + activeCount * 8 + 2) return false;
            ulong previous = 0;
            for (int i = 0; i < activeCount; i++)
            {
                ulong actor = ReadUInt64(payload, ref offset);
                if (actor == 0)
                {
                    failure = CheckpointManifestFailure.InvalidRoster;
                    return false;
                }
                if (i != 0 && actor <= previous)
                {
                    failure = actor == previous ? CheckpointManifestFailure.DuplicateRosterMember
                        : CheckpointManifestFailure.InvalidOrder;
                    return false;
                }
                previous = actor;
            }
            characterCount = ReadUInt16(payload, ref offset);
            if (!ValidateCounts(characterCount, activeCount, out failure)) return false;
            int expectedLength = offset + characterCount * CharacterBodyBytes;
            if (payload.Length != expectedLength)
            {
                failure = payload.Length > expectedLength ? CheckpointManifestFailure.TrailingData
                    : CheckpointManifestFailure.MalformedPayload;
                return false;
            }
            previous = 0;
            for (int i = 0; i < characterCount; i++)
            {
                ulong actor = ReadUInt64(payload, ref offset);
                if (actor == 0)
                {
                    failure = CheckpointManifestFailure.InvalidCharacter;
                    return false;
                }
                if (i != 0 && actor <= previous)
                {
                    failure = actor == previous ? CheckpointManifestFailure.DuplicateCharacter
                        : CheckpointManifestFailure.InvalidOrder;
                    return false;
                }
                previous = actor;
                offset += CharacterBodyBytes - 8;
            }
            failure = CheckpointManifestFailure.None;
            return true;
        }

        private static bool ValidateCounts(int characterCount, int activeCount,
            out CheckpointManifestFailure failure)
        {
            if (characterCount < 1 || characterCount > CheckpointManifest.MaxCharacters)
            {
                failure = CheckpointManifestFailure.CharacterLimitExceeded;
                return false;
            }
            if (activeCount < 1 || activeCount > CheckpointManifest.MaxActivePlayers)
            {
                failure = CheckpointManifestFailure.InvalidRoster;
                return false;
            }
            failure = CheckpointManifestFailure.None;
            return true;
        }

        private static void WriteBlob(byte[] payload, ref int offset, CheckpointBlobReference blob)
        {
            WriteUInt16(payload, ref offset, blob.FormatVersion);
            WriteUInt64(payload, ref offset, blob.ByteLength);
            byte[] hash = blob.GetHash();
            Buffer.BlockCopy(hash, 0, payload, offset, 32);
            offset += 32;
        }

        private static void WriteBootstrapPurpose(byte[] payload, ref int offset,
            CheckpointBootstrapPurpose purpose)
        {
            payload[offset++] = (byte)purpose.Phase;
            byte[] bootstrapId = purpose.BootstrapId.ToByteArray();
            // Keep durable identifiers in RFC 4122 byte order, matching the
            // campaign-lineage and other checkpoint codecs.
            payload[offset++] = bootstrapId[3];
            payload[offset++] = bootstrapId[2];
            payload[offset++] = bootstrapId[1];
            payload[offset++] = bootstrapId[0];
            payload[offset++] = bootstrapId[5];
            payload[offset++] = bootstrapId[4];
            payload[offset++] = bootstrapId[7];
            payload[offset++] = bootstrapId[6];
            for (int i = 8; i < bootstrapId.Length; i++)
                payload[offset++] = bootstrapId[i];
            WriteUInt64(payload, ref offset, purpose.HostSteamId);
            payload[offset++] = (byte)purpose.AcceptedRosterCount;
            for (int i = 0; i < purpose.AcceptedRosterCount; i++)
                WriteUInt64(payload, ref offset, purpose.GetAcceptedRosterMember(i));
        }

        private static bool TryValidateBootstrapPurpose(byte[] payload, ref int offset,
            out CheckpointManifestFailure failure)
        {
            failure = CheckpointManifestFailure.InvalidBootstrapPurpose;
            if (payload == null || offset < 0 || offset > payload.Length - BootstrapPurposeFixedBytes)
                return false;
            byte phase = payload[offset++];
            if (phase != (byte)CheckpointBootstrapPhase.FreshEnrollmentBase &&
                phase != (byte)CheckpointBootstrapPhase.EnrollmentComplete) return false;
            var bootstrapIdBytes = new byte[16];
            Buffer.BlockCopy(payload, offset, bootstrapIdBytes, 0, bootstrapIdBytes.Length);
            offset += bootstrapIdBytes.Length;
            if (new Guid(bootstrapIdBytes) == Guid.Empty) return false;
            ulong hostSteamId = ReadUInt64(payload, ref offset);
            if (hostSteamId == 0) return false;
            int count = payload[offset++];
            if (count < 1 || count > CheckpointManifest.MaxActivePlayers ||
                offset > payload.Length - count * 8) return false;
            ulong previous = 0;
            bool hasHost = false;
            for (int i = 0; i < count; i++)
            {
                ulong actor = ReadUInt64(payload, ref offset);
                if (actor == 0) return false;
                if (i != 0 && actor <= previous)
                {
                    failure = actor == previous ? CheckpointManifestFailure.DuplicateRosterMember
                        : CheckpointManifestFailure.InvalidOrder;
                    return false;
                }
                hasHost |= actor == hostSteamId;
                previous = actor;
            }
            if (!hasHost) return false;
            failure = CheckpointManifestFailure.None;
            return true;
        }

        // Bounded and checked before any allocation: a count of 1 to 64, then per member a
        // name length of 1 to 32, an ASCII name of the legal form, a non-zero digest, and a
        // name strictly after the previous one.
        internal static bool TryValidateRootMemberDigests(byte[] payload, ref int offset,
            out CheckpointManifestFailure failure)
        {
            failure = CheckpointManifestFailure.InvalidRootDigests;
            if (payload == null || offset < 0 || offset >= payload.Length) return false;
            int count = payload[offset++];
            if (count < 1 || count > CheckpointRootDigestSet.MaximumMembers) return false;
            string previous = null;
            for (int i = 0; i < count; i++)
            {
                if (offset >= payload.Length) return false;
                int nameLength = payload[offset++];
                if (nameLength < 1 || nameLength > CheckpointRootDigestSet.MaximumNameBytes ||
                    offset > payload.Length - nameLength - CheckpointRootDigestSet.DigestBytes)
                    return false;
                string name = Encoding.ASCII.GetString(payload, offset, nameLength);
                if (!CheckpointRootDigestSet.IsValidName(name)) return false;
                offset += nameLength;
                bool nonZero = false;
                for (int b = 0; b < CheckpointRootDigestSet.DigestBytes; b++)
                    nonZero |= payload[offset + b] != 0;
                if (!nonZero) return false;
                offset += CheckpointRootDigestSet.DigestBytes;
                if (previous != null)
                {
                    int order = string.CompareOrdinal(previous, name);
                    if (order == 0)
                    {
                        failure = CheckpointManifestFailure.InvalidRootDigests;
                        return false;
                    }
                    if (order > 0)
                    {
                        failure = CheckpointManifestFailure.InvalidOrder;
                        return false;
                    }
                }
                previous = name;
            }
            failure = CheckpointManifestFailure.None;
            return true;
        }

        private static void WriteRootMemberDigests(byte[] payload, ref int offset,
            CheckpointRootDigestSet set)
        {
            payload[offset++] = (byte)set.Count;
            for (int i = 0; i < set.Count; i++)
            {
                byte[] name = Encoding.ASCII.GetBytes(set.GetName(i));
                payload[offset++] = (byte)name.Length;
                Buffer.BlockCopy(name, 0, payload, offset, name.Length);
                offset += name.Length;
                byte[] digest = set.GetDigest(i);
                Buffer.BlockCopy(digest, 0, payload, offset, digest.Length);
                offset += digest.Length;
            }
        }

        private static bool ReadBlob(byte[] payload, ref int offset,
            out CheckpointBlobReference blob, out CheckpointManifestFailure failure)
        {
            ushort version = ReadUInt16(payload, ref offset);
            ulong length = ReadUInt64(payload, ref offset);
            var hash = new byte[32];
            Buffer.BlockCopy(payload, offset, hash, 0, hash.Length);
            offset += hash.Length;
            return CheckpointBlobReference.TryCreate(version, length, hash, out blob, out failure);
        }

        private static void WriteUInt16(byte[] payload, ref int offset, ushort value)
        {
            payload[offset++] = (byte)value;
            payload[offset++] = (byte)(value >> 8);
        }

        private static ushort ReadUInt16(byte[] payload, ref int offset)
        {
            int low = payload[offset++];
            return (ushort)(low | payload[offset++] << 8);
        }

        private static void WriteUInt64(byte[] payload, ref int offset, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                payload[offset++] = (byte)(value >> shift);
        }

        private static ulong ReadUInt64(byte[] payload, ref int offset)
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)payload[offset++] << shift;
            return value;
        }
    }
}
