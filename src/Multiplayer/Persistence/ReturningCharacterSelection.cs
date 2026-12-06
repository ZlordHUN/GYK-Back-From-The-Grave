using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Why a metadata-only returning-character candidate was refused.</summary>
    internal enum ReturningCharacterCandidateFailure : byte
    {
        None,

        /// <summary>The caller supplied an absent or malformed identity/record.</summary>
        InvalidInput,

        /// <summary>The recorded record does not name the requesting character.</summary>
        ForeignCharacter,

        /// <summary>The caller-provided liveness check returned false.</summary>
        CallerNotLive,

        /// <summary>The liveness check was missing or threw.</summary>
        CallerLivenessUnavailable,

        /// <summary>Ancestry, campaign or revision is not proven at the current head.</summary>
        AncestryRefused,

        /// <summary>The exact committed head could not be recovered and opened.</summary>
        HeadUnavailable,

        /// <summary>The current index does not name this character.</summary>
        CharacterNotIndexed,

        /// <summary>An older record needs a fresh capture and publication first.</summary>
        CarryForwardRequiresFreshCapture,

        /// <summary>The indexed record is not the exact record the caller held.</summary>
        ReferenceMismatch,

        /// <summary>The selection was valid but the head advanced before it returned.</summary>
        Superseded,

        /// <summary>The exact retained record bytes could not be read.</summary>
        ContentReadFailed,

        /// <summary>The retained bytes did not match the indexed length or digest.</summary>
        ContentMismatch
    }

    /// <summary>
    /// Metadata describing the exact current committed head and the character
    /// record indexed in it. This candidate grants no install, spawn,
    /// carry-forward or native authority, and it never writes a profile.
    /// </summary>
    internal sealed class ReturningCharacterSelectionCandidate
    {
        private readonly byte[] characterDigest;

        internal ReturningCharacterSelectionCandidate(CampaignHeadReference head,
            ulong characterRevision, byte[] characterDigest)
        {
            Head = head;
            CharacterRevision = characterRevision;
            this.characterDigest = (byte[])characterDigest.Clone();
        }

        internal CampaignHeadReference Head { get; }

        /// <summary>The selected character's own revision inside the head.</summary>
        internal ulong CharacterRevision { get; }

        /// <summary>A defensive copy of the selected record's content digest.</summary>
        internal byte[] GetCharacterDigest() => (byte[])characterDigest.Clone();

        /// <summary>
        /// True only when the candidate pins a defensive copy of the exact
        /// indexed record digest. This does not authorize loading or installation.
        /// </summary>
        internal bool IsExactRecord => characterDigest != null;
    }

    /// <summary>
    /// A metadata-only coordinator seam. It composes existing record decisions
    /// instead of re-deriving ancestry:
    /// <see cref="CheckpointPublicationStore.DecideReturnAtCurrent"/> decides
    /// against the recovered current head, and the exact character reference is
    /// read from the same verified snapshot's revision index. Recovery may repair
    /// durable publication state, so this selector is not an entirely read-only
    /// storage operation.
    /// <para>
    /// The liveness callback is only a caller-provided liveness signal. It is not
    /// an authenticated actor/session check or an A21 typed fresh-preparation
    /// proof. A returned candidate has no live install caller today and cannot
    /// enable ordinary return. Live installation remains blocked until the
    /// actual actor/session and typed A21 proof are validated at that boundary.
    /// </para>
    /// <para>
    /// A carry-forward decision is refused here for the same reason: the local
    /// record is older than the head, so it may only proceed after a fresh
    /// capture produces a new revision. Selecting the host's newer record and
    /// binding the local profile to it would claim byte identity the profile
    /// does not have.
    /// </para>
    /// </summary>
    internal static class ReturningCharacterSelector
    {
        /// <summary>
        /// Describe the exact current indexed record for one returning
        /// character. <paramref name="callerIsStillLive"/> is checked before
        /// storage access and again before returning metadata, but it is only a
        /// liveness check and grants no load/install authority.
        /// </summary>
        internal static bool TrySelectCurrent(string root, Guid campaignId,
            ulong steamId, CharacterRecordLineage recordedRecord,
            Func<bool> callerIsStillLive,
            out ReturningCharacterSelectionCandidate selection,
            out ReturningCharacterCandidateFailure failure)
        {
            selection = null;
            failure = ReturningCharacterCandidateFailure.InvalidInput;
            if (string.IsNullOrEmpty(root) || campaignId == Guid.Empty ||
                steamId == 0UL || recordedRecord == null ||
                recordedRecord.SteamId != steamId)
            {
                failure = recordedRecord != null &&
                    recordedRecord.SteamId != steamId
                    ? ReturningCharacterCandidateFailure.ForeignCharacter
                    : ReturningCharacterCandidateFailure.InvalidInput;
                return false;
            }
            if (recordedRecord.Head.CampaignId != campaignId)
            {
                failure = ReturningCharacterCandidateFailure.AncestryRefused;
                return false;
            }

            if (!TryCheckCallerLiveness(callerIsStillLive, out failure))
                return false;

            CharacterRecordDecision decision =
                CheckpointPublicationStore.DecideReturnAtCurrent(root, campaignId,
                    steamId, recordedRecord, out _, out _);
            if (decision == CharacterRecordDecision.CarryForward)
            {
                failure = ReturningCharacterCandidateFailure.CarryForwardRequiresFreshCapture;
                return false;
            }
            if (decision == CharacterRecordDecision.UnknownCharacter)
            {
                failure = ReturningCharacterCandidateFailure.CharacterNotIndexed;
                return false;
            }
            if (decision != CharacterRecordDecision.Current)
            {
                failure = ReturningCharacterCandidateFailure.AncestryRefused;
                return false;
            }

            if (!CheckpointPublicationStore.TryRecoverAndOpenIndexedCurrent(root,
                    campaignId, out CheckpointCommittedSnapshot snapshot, out _, out _) ||
                snapshot == null)
            {
                failure = ReturningCharacterCandidateFailure.HeadUnavailable;
                return false;
            }

            using (snapshot)
            {
                if (!snapshot.RevisionIndex.TryGetCharacter(steamId,
                        out CheckpointCharacterReference character) ||
                    character == null)
                {
                    failure = ReturningCharacterCandidateFailure.CharacterNotIndexed;
                    return false;
                }

                // The decision compared the retained records; this comparison
                // pins the exact indexed bytes the caller will be bound to.
                if (character.Revision != recordedRecord.CharacterRevision ||
                    !SameBytes(character.State.GetHash(),
                        recordedRecord.GetCharacterDigest()))
                {
                    failure = ReturningCharacterCandidateFailure.ReferenceMismatch;
                    return false;
                }

                if (!CampaignHeadReference.TryCreate(snapshot.Reference.CampaignId,
                        snapshot.Reference.Revision, snapshot.Reference.GetManifestHash(),
                        out CampaignHeadReference head, out _) || head == null)
                {
                    failure = ReturningCharacterCandidateFailure.HeadUnavailable;
                    return false;
                }

                // DecideReturnAtCurrent answered Current only for the recorded
                // head itself. If the recovered head is different, the campaign
                // advanced between the decision and this open; do not adopt the
                // newer head without an ancestry proof.
                if (!recordedRecord.Head.Equals(head))
                {
                    failure = ReturningCharacterCandidateFailure.Superseded;
                    return false;
                }

                if (!TryCheckCallerLiveness(callerIsStillLive, out failure))
                    return false;
                if (!snapshot.IsOpen || !snapshot.IsCurrentCommittedHead())
                {
                    failure = ReturningCharacterCandidateFailure.Superseded;
                    return false;
                }

                selection = new ReturningCharacterSelectionCandidate(head,
                    character.Revision, character.State.GetHash());
                failure = ReturningCharacterCandidateFailure.None;
                return true;
            }
        }

        private static bool TryCheckCallerLiveness(Func<bool> callerIsStillLive,
            out ReturningCharacterCandidateFailure failure)
        {
            failure = ReturningCharacterCandidateFailure.CallerLivenessUnavailable;
            if (callerIsStillLive == null) return false;
            try
            {
                if (!callerIsStillLive())
                {
                    failure = ReturningCharacterCandidateFailure.CallerNotLive;
                    return false;
                }
            }
            catch (Exception)
            {
                // The caller's liveness callback is a boundary check; callback
                // exceptions must not escape as a candidate.
                return false;
            }
            failure = ReturningCharacterCandidateFailure.None;
            return true;
        }

        internal static string Describe(ReturningCharacterCandidateFailure failure)
        {
            switch (failure)
            {
                case ReturningCharacterCandidateFailure.None: return "none";
                case ReturningCharacterCandidateFailure.InvalidInput:
                    return "invalid_input";
                case ReturningCharacterCandidateFailure.ForeignCharacter:
                    return "foreign_character";
                case ReturningCharacterCandidateFailure.CallerNotLive:
                    return "caller_not_live";
                case ReturningCharacterCandidateFailure.CallerLivenessUnavailable:
                    return "caller_liveness_unavailable";
                case ReturningCharacterCandidateFailure.AncestryRefused:
                    return "ancestry_refused";
                case ReturningCharacterCandidateFailure.HeadUnavailable:
                    return "head_unavailable";
                case ReturningCharacterCandidateFailure.CharacterNotIndexed:
                    return "character_not_indexed";
                case ReturningCharacterCandidateFailure.CarryForwardRequiresFreshCapture:
                    return "carry_forward_requires_fresh_capture";
                case ReturningCharacterCandidateFailure.ReferenceMismatch:
                    return "reference_mismatch";
                case ReturningCharacterCandidateFailure.Superseded:
                    return "superseded";
                case ReturningCharacterCandidateFailure.ContentReadFailed:
                    return "content_read_failed";
                case ReturningCharacterCandidateFailure.ContentMismatch:
                    return "content_mismatch";
                default: return "unknown";
            }
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++)
                difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
