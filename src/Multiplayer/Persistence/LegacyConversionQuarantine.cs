using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Runs the typed admission ports of a typed host checkpoint (the character port over
    /// <c>JoinerProfileManager.TryReadTypedCapsule</c> and the native preflight over the
    /// ingress profile) on a conversion's staged candidate, with no stopped-save cut, and sorts
    /// a refusal into one of two kinds: the candidate itself is refused (the same bytes will be
    /// refused again, so the slot is quarantined), or the check could not give a verdict now (a
    /// busy decode permit, an unavailable profile, a fault, a fence that ended; the conversion
    /// defers and the next selection tries again). One gate serves one attempt.
    /// </summary>
    internal sealed class LegacyConversionAdmissionGate
    {
        private readonly ICompleteCheckpointTypedAdmission admission;
        private readonly Func<bool> isCurrent;

        internal LegacyConversionAdmissionGate(ICompleteCheckpointTypedAdmission typedAdmission,
            Func<bool> fence)
        {
            admission = typedAdmission;
            isCurrent = fence;
        }

        /// <summary>The admission judged the candidate and refused it.</summary>
        internal bool Refused { get; private set; }

        /// <summary>The admission could not give a verdict now.</summary>
        internal bool Unavailable { get; private set; }

        internal bool TryAdmit(CheckpointStagedCandidate staged, CheckpointManifest exactParentManifest,
            out string why)
        {
            why = "the typed admission gave no verdict";
            if (admission == null || isCurrent == null)
            {
                Unavailable = true;
                return false;
            }
            CompleteCheckpointAdmissionRefusal refusal = null;
            bool admitted;
            try { admitted = admission.TryAdmit(staged, exactParentManifest, isCurrent, out refusal); }
            catch (Exception)
            {
                Unavailable = true;
                why = "the typed admission stopped before a verdict";
                return false;
            }
            if (admitted) return true;

            bool fenceLost;
            try { fenceLost = !isCurrent(); }
            catch (Exception) { fenceLost = true; }
            string detail = refusal == null ? "no reason given"
                : refusal.Failure + (string.IsNullOrEmpty(refusal.Detail) ? string.Empty : ": " + refusal.Detail);
            if (fenceLost || IsTransient(refusal))
            {
                Unavailable = true;
                why = "the typed admission could not judge the candidate now (" + detail + ")";
                return false;
            }
            Refused = true;
            why = "the typed admission refused the candidate (" + detail + ")";
            return false;
        }

        private static bool IsTransient(CompleteCheckpointAdmissionRefusal refusal)
        {
            if (refusal == null) return false;
            switch (refusal.Failure)
            {
                case CompleteCheckpointAdmissionFailure.AuthorityNotCurrent:
                case CompleteCheckpointAdmissionFailure.AdmissionFault:
                    return true;
                case CompleteCheckpointAdmissionFailure.NativeSaveRefused:
                    // The native admission names which of its three checks refused: only the
                    // preflight over the bytes is a verdict on the save. A busy decode permit, an
                    // unavailable profile or a fault says nothing about the save.
                    return refusal.Detail != null &&
                        (refusal.Detail.StartsWith("native save decode permit refused", StringComparison.Ordinal) ||
                         refusal.Detail.StartsWith("native save profile unavailable", StringComparison.Ordinal) ||
                         refusal.Detail.StartsWith("native GameSave admission threw", StringComparison.Ordinal) ||
                         refusal.Detail.StartsWith("native GameSave admission has no exact input", StringComparison.Ordinal));
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// The durable record that a conversion of one exact legacy save was refused for a reason the
    /// game's own load decided. It exists so that a save the game refuses (or whose captured
    /// character the typed admission refuses) is not loaded again at every selection and the menu
    /// can say so without loading anything. Every other quarantine is re-derived cheaply from the
    /// slot's files and the conversion's own records each time, and needs no record.
    /// </summary>
    internal sealed class LegacyConversionQuarantine
    {
        private readonly byte[] key;
        private readonly byte[] encoded;

        internal LegacyConversionQuarantine(byte[] claimKey, LegacyConversionReason reason, byte[] ownedEncoded)
        {
            key = claimKey;
            Reason = reason;
            encoded = ownedEncoded;
        }

        internal LegacyConversionReason Reason { get; }
        internal byte[] GetKey() => (byte[])key.Clone();
        internal byte[] GetEncodedBytes() => (byte[])encoded.Clone();
    }

    /// <summary>
    /// Canonical bytes of a <see cref="LegacyConversionQuarantine"/>:
    /// <code>"GKLQ" | version 1 | claim key (32) | reason (1) | SHA-256 of all preceding bytes</code>
    /// Only the reasons <see cref="IsRecordable"/> names can be written or read.
    /// </summary>
    internal static class LegacyConversionQuarantineCodec
    {
        internal const byte Version = 1;
        internal const int EncodedBytes = 4 + 1 + 32 + 1 + LegacyConversionCaptureCodec.ChecksumBytes;
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'L', (byte)'Q' };

        /// <summary>The refusals that depend on the game's load or the typed admission of the captured bytes.</summary>
        internal static bool IsRecordable(LegacyConversionReason reason) =>
            reason == LegacyConversionReason.LiveSaveRefused ||
            reason == LegacyConversionReason.LiveHostMismatch ||
            reason == LegacyConversionReason.LiveRecordInvalid ||
            reason == LegacyConversionReason.AdmissionRefused;

        internal static bool TryCreate(byte[] claimKey, LegacyConversionReason reason,
            out LegacyConversionQuarantine quarantine, out LegacyConversionRecordFailure failure)
        {
            quarantine = null;
            failure = LegacyConversionRecordFailure.InvalidClaimDigest;
            if (!LegacyConversionRecordBytes.IsDigest(claimKey)) return false;
            failure = LegacyConversionRecordFailure.InvalidReason;
            if (!IsRecordable(reason)) return false;
            using (var body = new MemoryStream())
            using (var writer = new BinaryWriter(body, Encoding.UTF8, true))
            {
                writer.Write(Magic);
                writer.Write(Version);
                writer.Write(claimKey);
                writer.Write((byte)reason);
                writer.Flush();
                quarantine = new LegacyConversionQuarantine((byte[])claimKey.Clone(), reason,
                    LegacyConversionRecordBytes.AppendChecksum(body.ToArray()));
            }
            failure = LegacyConversionRecordFailure.None;
            return true;
        }

        internal static bool TryDecode(byte[] bytes, out LegacyConversionQuarantine quarantine,
            out LegacyConversionRecordFailure failure)
        {
            quarantine = null;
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
            var claimKey = new byte[32];
            Buffer.BlockCopy(frozen, Magic.Length + 1, claimKey, 0, 32);
            var reason = (LegacyConversionReason)frozen[Magic.Length + 1 + 32];
            if (!TryCreate(claimKey, reason, out quarantine, out failure)) return false;
            if (!LegacyConversionRecordBytes.SameBytes(quarantine.GetEncodedBytes(), frozen))
            {
                quarantine = null;
                failure = LegacyConversionRecordFailure.NonCanonical;
                return false;
            }
            return true;
        }
    }
}
