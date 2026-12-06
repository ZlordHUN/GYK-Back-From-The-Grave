using System;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        private static bool IsCapsulePreparationCurrent(Func<bool> predicate)
        {
            try { return predicate != null && predicate(); }
            catch { return false; }
        }

        /// <summary>
        /// Immutable content custody for one semantically admitted native
        /// checkpoint capsule. It preserves exact bytes and frame version only;
        /// it does not prove current checkpoint membership or validate sidecars
        /// against a selected campaign obligations ledger.
        /// </summary>
        private sealed class FrozenCampaignCharacterCapsule
        {
            private readonly CampaignCharacterRecordFrame frame;

            private FrozenCampaignCharacterCapsule(
                CampaignCharacterRecordFrame ownedFrame)
            {
                frame = ownedFrame;
            }

            internal ulong OwnerSteamId => frame.SteamId;
            internal ulong CharacterRevision => frame.CharacterRevision;
            internal byte EncodingVersion => frame.EncodingVersion;
            internal ushort ProfileFormatVersion => frame.ProfileFormatVersion;
            internal CampaignCharacterRecordFrame Frame => frame;
            internal CampaignCharacterCapsuleGrantReceipts GrantReceipts =>
                frame.GrantReceipts;
            internal CampaignCharacterArtifactProjectionSection ArtifactProjections =>
                frame.ArtifactProjections;
            internal byte[] GetEncodedBytes() => frame.GetEncodedBytes();

            internal static bool TryDecode(byte[] bytes, ulong expectedOwner,
                out FrozenCampaignCharacterCapsule custody,
                out CampaignCharacterRecordFailure failure)
            {
                custody = null;
                if (!CampaignCharacterRecordCodec.TryDecodeOpaque(bytes,
                        out CampaignCharacterRecordFrame decoded, out failure))
                    return false;
                if (expectedOwner == 0UL || decoded.SteamId != expectedOwner)
                {
                    failure = expectedOwner == 0UL
                        ? CampaignCharacterRecordFailure.InvalidOwner
                        : CampaignCharacterRecordFailure.OwnerMismatch;
                    return false;
                }
                custody = new FrozenCampaignCharacterCapsule(decoded);
                failure = CampaignCharacterRecordFailure.None;
                return true;
            }

            internal static FrozenCampaignCharacterCapsule FromDecodedFrame(
                CampaignCharacterRecordFrame decoded)
            {
                return decoded == null
                    ? null
                    : new FrozenCampaignCharacterCapsule(decoded);
            }

            internal bool TryPrepareFreshInstallCandidate(ulong expectedOwner,
                Func<bool> isCurrent, out JoinerProfile candidate,
                out CampaignCharacterRecordFailure failure)
            {
                candidate = null;
                failure = CampaignCharacterRecordFailure.OwnerMismatch;
                if (expectedOwner == 0UL || frame.SteamId != expectedOwner)
                    return false;
                if (!IsCapsulePreparationCurrent(isCurrent))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                byte[] frozenBytes = frame.GetEncodedBytes();
                if (!JoinerProfile.TryDeserializeCheckpointCharacter(frozenBytes,
                        expectedOwner, isCurrent, out JoinerProfile parsed,
                        out failure))
                    return false;
                if (!IsCapsulePreparationCurrent(isCurrent))
                {
                    candidate = null;
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                candidate = parsed;
                return true;
            }
        }

        private static bool TryDecodeLocalProfileEnvelope(byte[] storageBytes,
            out byte[] profileRecordBytes,
            out FrozenCampaignCharacterCapsule capsuleCustody,
            out CampaignCharacterProfileEnvelopeFailure failure)
        {
            profileRecordBytes = storageBytes;
            capsuleCustody = null;
            failure = CampaignCharacterProfileEnvelopeFailure.None;
            if (!CampaignCharacterProfileEnvelope.HasMagic(storageBytes))
                return true;

            if (!CampaignCharacterProfileEnvelope.TryDecode(storageBytes,
                    out CampaignCharacterProfileEnvelope envelope, out failure))
            {
                profileRecordBytes = null;
                return false;
            }
            profileRecordBytes = envelope.GetProfileRecordBytes();
            capsuleCustody = FrozenCampaignCharacterCapsule.FromDecodedFrame(
                envelope.CapsuleFrame);
            if (capsuleCustody != null) return true;
            profileRecordBytes = null;
            failure = CampaignCharacterProfileEnvelopeFailure.InvalidCapsule;
            return false;
        }

        private bool TryValidateSourceCapsuleForCurrentPreparation(
            JoinerProfile profile, SteamIdCharacterHandle expectedCharacter,
            Func<bool> isCurrent, out string error)
        {
            error = string.Empty;
            if (profile == null || expectedCharacter == null || isCurrent == null)
            {
                error = "The source capsule preparation binding is incomplete.";
                return false;
            }
            FrozenCampaignCharacterCapsule custody = profile.SourceCapsuleCustody;
            if (custody == null)
            {
                if (isCurrent()) return true;
                error = "The character preparation was replaced while reading its profile.";
                return false;
            }
            if (custody.OwnerSteamId != expectedCharacter.SteamId ||
                profile.CapsuleCharacterSteamId != expectedCharacter.SteamId)
            {
                error = "The retained checkpoint capsule belongs to another character.";
                return false;
            }
            if (!custody.TryPrepareFreshInstallCandidate(expectedCharacter.SteamId,
                    isCurrent, out JoinerProfile semanticCandidate,
                    out CampaignCharacterRecordFailure failure))
            {
                error = "The retained checkpoint capsule could not be freshly admitted (" +
                    failure + ").";
                return false;
            }
            // This candidate validates the immutable source content only. The
            // active local profile remains the separately loaded live record;
            // an older capsule must never roll back a newer local capture.
            semanticCandidate = null;
            if (!isCurrent())
            {
                error = "The character preparation was replaced after capsule admission.";
                return false;
            }
            return true;
        }
    }

    public partial class JoinerProfileManager
    {
        private sealed partial class JoinerProfile
        {
            internal FrozenCampaignCharacterCapsule SourceCapsuleCustody =>
                sourceCapsuleCustody;
            internal ulong CapsuleCharacterSteamId => characterSteamId;
            internal int CapsuleSourceFormatVersion => sourceFormatVersion;
            internal PersonalMixedStatResiduals CapsuleMixedStatResiduals =>
                mixedStatResiduals;

            internal bool TryAttachSourceCapsuleCustody(
                FrozenCampaignCharacterCapsule custody)
            {
                if (custody == null || characterSteamId == 0UL ||
                    custody.OwnerSteamId != characterSteamId ||
                    custody.CharacterRevision == 0UL)
                    return false;

                if (sourceCapsuleCustody != null)
                {
                    byte[] current = sourceCapsuleCustody.GetEncodedBytes();
                    byte[] incoming = custody.GetEncodedBytes();
                    if (!BytesEqual(current, incoming))
                        return false;
                }
                sourceCapsuleCustody = custody;
                return true;
            }

            /// <summary>
            /// Decodes the retained exact source capsule into a new detached
            /// native profile candidate each time. The returned mutable candidate
            /// is for one install preparation; frozen custody remains unchanged.
            /// </summary>
            public bool TryPrepareFreshCheckpointInstallCandidate(
                ulong expectedOwner, Func<bool> isCurrent,
                out JoinerProfile candidate,
                out CampaignCharacterRecordFailure failure)
            {
                candidate = null;
                if (sourceCapsuleCustody == null)
                {
                    failure = CampaignCharacterRecordFailure.MissingSnapshot;
                    return false;
                }
                return sourceCapsuleCustody.TryPrepareFreshInstallCandidate(
                    expectedOwner, isCurrent, out candidate, out failure);
            }
        }
    }
}
