using System;
using System.IO;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Exact retained-character bytes prepared for one returning character at
    /// one verified committed head, bound to the opaque owner that requested
    /// the preparation.
    /// <para>
    /// This is content preparation only. It grants no actor/session
    /// authentication, no fresh-capture (A21) proof, no native install
    /// permission and no gameplay authority. A caller must still validate the
    /// authenticated actor and session, and must call <see cref="IsCurrent"/>
    /// again at the install boundary after its last callback.
    /// </para>
    /// <para>
    /// Dispose clears the internal bytes and prevents future byte copies. A
    /// defensive copy already returned to a caller remains valid and cannot be
    /// revoked. The head metadata remains readable because it names content
    /// that was verified, not live authority.
    /// </para>
    /// </summary>
    internal sealed class ReturningCharacterRecordPreparation : IDisposable
    {
        private readonly object gate = new object();
        private readonly object exactOwner;
        private readonly string root;
        private readonly CampaignRevisionReference reference;
        private byte[] characterBytes;

        internal ReturningCharacterRecordPreparation(string ownedRoot,
            CampaignHeadReference head, CampaignRevisionReference ownedReference,
            ulong characterRevision, byte[] ownedCharacterBytes, object ownedOwner)
        {
            root = ownedRoot;
            Head = head;
            reference = ownedReference;
            CharacterRevision = characterRevision;
            characterBytes = ownedCharacterBytes;
            exactOwner = ownedOwner;
        }

        /// <summary>The exact committed head the prepared bytes belong to.</summary>
        internal CampaignHeadReference Head { get; }

        /// <summary>The selected character's own revision inside that head.</summary>
        internal ulong CharacterRevision { get; }

        /// <summary>
        /// True only while this preparation is bound to the exact opaque owner,
        /// campaign and head reference it was prepared for. This is an ownership
        /// check, not authenticated actor/session validation.
        /// </summary>
        internal bool IsBoundTo(object owner, Guid campaignId,
            CampaignHeadReference headReference)
        {
            lock (gate)
            {
                return characterBytes != null && owner != null &&
                    ReferenceEquals(exactOwner, owner) &&
                    campaignId != Guid.Empty && campaignId == Head.CampaignId &&
                    headReference != null && Head.Equals(headReference);
            }
        }

        /// <summary>
        /// A defensive copy of the exact retained record bytes. Throws after
        /// dispose; the copy stays valid because it never aliases the internal
        /// buffer.
        /// </summary>
        internal byte[] GetCharacterBytes()
        {
            lock (gate)
            {
                if (characterBytes == null)
                    throw new ObjectDisposedException(
                        nameof(ReturningCharacterRecordPreparation));
                return (byte[])characterBytes.Clone();
            }
        }

        /// <summary>
        /// Copies the exact retained record bytes to <paramref name="destination"/>
        /// without closing it. Returns false after dispose, for a null
        /// destination, or when the destination write fails.
        /// </summary>
        internal bool TryCopyTo(Stream destination)
        {
            if (destination == null) return false;
            byte[] copy;
            lock (gate)
            {
                if (characterBytes == null) return false;
                copy = (byte[])characterBytes.Clone();
            }
            try
            {
                destination.Write(copy, 0, copy.Length);
                return true;
            }
            catch (Exception)
            {
                // A failing destination is a caller-side boundary failure; never
                // let it escape as if the preparation had been consumed.
                return false;
            }
        }

        /// <summary>
        /// Rechecks that the prepared head is still the campaign's committed
        /// head. This re-reads storage under the publication root lease, so it
        /// must be called again after callbacks and immediately before use.
        /// </summary>
        internal bool IsCurrent()
            => IsCurrent(CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);

        /// <summary>
        /// Rechecks the head through the local publication-file seam and then
        /// rechecks this preparation's lifetime after storage I/O. The overload
        /// permits deterministic lifetime-race testing with the existing bounded
        /// file adapter; production callers use <see cref="IsCurrent()"/>.
        /// </summary>
        internal bool IsCurrent(ICheckpointPublicationFiles files)
        {
            lock (gate)
            {
                if (characterBytes == null || files == null) return false;
            }
            bool current;
            try
            {
                current = CheckpointPublicationStore.IsCurrentCommittedHead(root,
                    reference, files);
            }
            catch (Exception)
            {
                return false;
            }
            lock (gate) return current && characterBytes != null;
        }

        public void Dispose()
        {
            lock (gate)
            {
                byte[] owned = characterBytes;
                characterBytes = null;
                if (owned != null) Array.Clear(owned, 0, owned.Length);
            }
        }
    }

    /// <summary>
    /// Prepares the exact indexed character record for an otherwise valid
    /// returning-character selection.
    /// <para>
    /// Selection alone is metadata. This factory reopens the exact head the
    /// selector described, requires the revision index to name the same
    /// revision and digest, reads the manifest-declared component bytes,
    /// rehashes them, and refuses any length or digest difference. It binds the
    /// result to the caller's opaque owner token. The returned preparation still
    /// does not authenticate the actor or authorize an install.
    /// </para>
    /// </summary>
    internal static class ReturningCharacterRecordPreparer
    {
        internal static bool TryPrepare(string root, Guid campaignId, ulong steamId,
            CharacterRecordLineage recordedRecord, object exactOwner,
            Func<bool> callerIsStillLive,
            out ReturningCharacterRecordPreparation preparation,
            out ReturningCharacterCandidateFailure failure)
        {
            preparation = null;
            if (exactOwner == null)
            {
                failure = ReturningCharacterCandidateFailure.InvalidInput;
                return false;
            }

            if (!ReturningCharacterSelector.TrySelectCurrent(root, campaignId,
                    steamId, recordedRecord, callerIsStillLive,
                    out ReturningCharacterSelectionCandidate selection,
                    out failure) || selection == null)
                return false;

            if (!CampaignRevisionReference.TryCreate(selection.Head.CampaignId,
                    selection.Head.Revision, selection.Head.GetDigest(),
                    out CampaignRevisionReference expectedReference, out _))
            {
                failure = ReturningCharacterCandidateFailure.HeadUnavailable;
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
                try
                {
                    // The selector answered for one exact head. Opening storage
                    // again may observe a newer head, but the newer head must
                    // never be substituted for the selected one.
                    if (snapshot.Reference == null ||
                        !snapshot.Reference.Equals(expectedReference))
                    {
                        failure = ReturningCharacterCandidateFailure.Superseded;
                        return false;
                    }

                    if (!snapshot.RevisionIndex.TryGetCharacter(steamId,
                            out CheckpointCharacterReference character) ||
                        character == null)
                    {
                        failure = ReturningCharacterCandidateFailure.CharacterNotIndexed;
                        return false;
                    }
                    if (character.SteamId != steamId ||
                        character.Revision != selection.CharacterRevision ||
                        !SameBytes(character.State.GetHash(),
                            selection.GetCharacterDigest()))
                    {
                        failure = ReturningCharacterCandidateFailure.ReferenceMismatch;
                        return false;
                    }
                    if (character.State.ByteLength == 0UL ||
                        character.State.ByteLength > CheckpointManifest.MaxCharacterBytes ||
                        !CampaignCharacterRecordCodec.IsSupportedEncodingVersion(
                            character.State.FormatVersion))
                    {
                        failure = ReturningCharacterCandidateFailure.ReferenceMismatch;
                        return false;
                    }

                    byte[] committedBytes;
                    using (Stream stream = snapshot.OpenCharacterRead(steamId))
                    {
                        if (!TryReadBounded(stream,
                                (int)CheckpointManifest.MaxCharacterBytes,
                                out committedBytes))
                        {
                            failure = ReturningCharacterCandidateFailure.ContentReadFailed;
                            return false;
                        }
                    }

                    if ((ulong)committedBytes.Length != character.State.ByteLength ||
                        !SameBytes(Sha256(committedBytes), character.State.GetHash()))
                    {
                        failure = ReturningCharacterCandidateFailure.ContentMismatch;
                        return false;
                    }

                    if (!TryCheckCallerLiveness(callerIsStillLive, out failure))
                        return false;
                    if (!snapshot.IsOpen || !snapshot.IsCurrentCommittedHead())
                    {
                        failure = ReturningCharacterCandidateFailure.Superseded;
                        return false;
                    }

                    preparation = new ReturningCharacterRecordPreparation(root,
                        selection.Head, expectedReference, character.Revision,
                        committedBytes, exactOwner);
                    failure = ReturningCharacterCandidateFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    // Storage/stream failures must not surface as a partially
                    // prepared record.
                    preparation = null;
                    failure = ReturningCharacterCandidateFailure.ContentReadFailed;
                    return false;
                }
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
                return false;
            }
            failure = ReturningCharacterCandidateFailure.None;
            return true;
        }

        private static bool TryReadBounded(Stream stream, int maximumBytes,
            out byte[] bytes)
        {
            bytes = null;
            if (stream == null || maximumBytes <= 0) return false;
            try
            {
                using (var output = new MemoryStream())
                {
                    var buffer = new byte[8192];
                    while (true)
                    {
                        int read = stream.Read(buffer, 0, buffer.Length);
                        if (read == 0) break;
                        if (output.Length > maximumBytes - (long)read) return false;
                        output.Write(buffer, 0, read);
                    }
                    if (output.Length == 0) return false;
                    bytes = output.ToArray();
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private static byte[] Sha256(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create())
                return algorithm.ComputeHash(bytes);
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
