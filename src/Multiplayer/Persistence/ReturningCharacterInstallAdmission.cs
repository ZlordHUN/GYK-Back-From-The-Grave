using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum ReturningCharacterInstallFailure
    {
        None,
        InvalidInput,
        OwnerMismatch,
        CampaignMismatch,
        ActorMismatch,
        SessionNotCurrent,
        FrameUnavailable,
        FrameMismatch,
        UnsupportedFrameVersion,
        UnsupportedProfileFormat,
        ProfileAdmissionRefused,
        ProfileAdmissionFailed,
        Superseded
    }

    /// <summary>
    /// Admits the exact prepared bytes for one returning character into a live
    /// install attempt without installing them.
    /// <para>
    /// The caller supplies the authenticated Steam ID, its own opaque accepted
    /// session token, campaign, exact committed head and native target. Admission
    /// rechecks the token's liveness, never authenticating it itself; the
    /// preparation's opaque owner binding, decodes the GKCR frame from the
    /// prepared bytes, requires the frame's own Steam ID and character revision
    /// to match, and passes the profile body to the caller's native/profile
    /// adapter. It then repeats the session and preparation-current checks after
    /// that callback.
    /// </para>
    /// <para>
    /// This is admission evidence only. It does not prove native serialization,
    /// mutate a profile, grant gameplay authority, or substitute for the caller's
    /// authenticated actor/session source. A caller must recheck
    /// <see cref="IsCurrent()"/> and <see cref="IsBoundTo"/> at the actual install
    /// boundary after its last callback, then dispose the admission and the
    /// preparation.
    /// </para>
    /// </summary>
    internal sealed class ReturningCharacterInstallAdmission : IDisposable
    {
        private readonly object gate = new object();
        private readonly ReturningCharacterRecordPreparation preparation;
        private readonly object exactOwner;
        private readonly object nativeTarget;
        private readonly Guid campaignId;
        private readonly CampaignHeadReference head;
        private readonly object acceptedSession;
        private readonly Func<bool> actorAndSessionStillCurrent;
        private byte[] frameBytes;
        private byte[] profileBody;
        private bool checkingCurrent;

        private ReturningCharacterInstallAdmission(
            ReturningCharacterRecordPreparation ownedPreparation,
            object ownedOwner, object ownedTarget, Guid ownedCampaignId,
            CampaignHeadReference ownedHead, object ownedSession,
            ulong steamId, ulong characterRevision, ushort profileFormatVersion,
            byte encodingVersion, byte[] ownedFrameBytes, byte[] ownedProfileBody,
            Func<bool> ownedActorAndSessionStillCurrent)
        {
            preparation = ownedPreparation;
            exactOwner = ownedOwner;
            nativeTarget = ownedTarget;
            campaignId = ownedCampaignId;
            head = ownedHead;
            acceptedSession = ownedSession;
            SteamId = steamId;
            CharacterRevision = characterRevision;
            ProfileFormatVersion = profileFormatVersion;
            EncodingVersion = encodingVersion;
            frameBytes = ownedFrameBytes;
            profileBody = ownedProfileBody;
            actorAndSessionStillCurrent = ownedActorAndSessionStillCurrent;
        }

        internal ulong SteamId { get; }
        internal ulong CharacterRevision { get; }
        internal ushort ProfileFormatVersion { get; }
        internal byte EncodingVersion { get; }

        /// <summary>
        /// True only while this admission is bound to the exact opaque owner,
        /// campaign, head, accepted session and native target it admitted for.
        /// </summary>
        internal bool IsBoundTo(object owner, Guid expectedCampaignId,
            CampaignHeadReference expectedHead, object expectedSessionId,
            object expectedTarget)
        {
            lock (gate)
            {
                return frameBytes != null && owner != null &&
                    ReferenceEquals(exactOwner, owner) &&
                    expectedCampaignId != Guid.Empty && expectedCampaignId == campaignId &&
                    expectedHead != null && head.Equals(expectedHead) &&
                    expectedSessionId != null &&
                    ReferenceEquals(expectedSessionId, acceptedSession) &&
                    expectedTarget != null &&
                    ReferenceEquals(nativeTarget, expectedTarget);
            }
        }

        internal byte[] GetFrameBytes()
        {
            lock (gate)
            {
                if (frameBytes == null)
                    throw new ObjectDisposedException(
                        nameof(ReturningCharacterInstallAdmission));
                return (byte[])frameBytes.Clone();
            }
        }

        internal byte[] GetProfileBody()
        {
            lock (gate)
            {
                if (profileBody == null)
                    throw new ObjectDisposedException(
                        nameof(ReturningCharacterInstallAdmission));
                return (byte[])profileBody.Clone();
            }
        }

        /// <summary>
        /// Rechecks the prepared head through the publication store and then this
        /// admission's lifetime. Call again after callbacks and immediately before
        /// install.
        /// </summary>
        internal bool IsCurrent() => IsCurrent(
            CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);

        internal bool IsCurrent(ICheckpointPublicationFiles files)
        {
            lock (gate)
            {
                if (frameBytes == null || files == null || checkingCurrent)
                    return false;
                checkingCurrent = true;
            }
            try
            {
                // Actor/session authority is independent of the prepared head.
                // Check it immediately before and after the storage read.
                if (!TryCheckLiveness(actorAndSessionStillCurrent)) return false;
                lock (gate)
                    if (frameBytes == null) return false;

                bool current;
                try { current = preparation.IsCurrent(files); }
                catch (Exception) { return false; }
                if (!current || !TryCheckLiveness(actorAndSessionStillCurrent))
                    return false;
                // The final actor/session callback may dispose the preparation
                // while returning true. Recheck its lifetime and exact binding
                // after that callback, as well as this admission's own lifetime.
                bool stillBound = preparation.IsBoundTo(exactOwner,
                    campaignId, head);
                lock (gate) return frameBytes != null && stillBound;
            }
            finally
            {
                lock (gate) checkingCurrent = false;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                Clear(ref frameBytes);
                Clear(ref profileBody);
            }
        }

        private static void Clear(ref byte[] bytes)
        {
            byte[] owned = bytes;
            bytes = null;
            if (owned != null) Array.Clear(owned, 0, owned.Length);
        }

        /// <summary>
        /// Admits one prepared record for a live install attempt the caller has
        /// authenticated. The profile callback receives the exact Steam ID,
        /// character revision, profile format and a defensive copy of the body
        /// decoded from the GKCR frame; a false result or an exception refuses
        /// admission. The caller's session-token predicate is checked before and after the callback and
        /// around the storage read. The head and binding are rechecked after the
        /// callback, and the preparation must still be the current committed
        /// head.
        /// </summary>
        internal static bool TryAdmit(
            ReturningCharacterRecordPreparation preparation,
            object exactOwner,
            Guid campaignId,
            CampaignHeadReference expectedHead,
            ulong authenticatedSteamId,
            object acceptedSession,
            object nativeTarget,
            Func<bool> actorAndSessionStillCurrent,
            ReturningProfileBodyAdmission admitProfileBody,
            out ReturningCharacterInstallAdmission admission,
            out ReturningCharacterInstallFailure failure)
        {
            admission = null;
            failure = ReturningCharacterInstallFailure.InvalidInput;
            if (preparation == null || exactOwner == null ||
                campaignId == Guid.Empty || expectedHead == null ||
                authenticatedSteamId == 0UL || acceptedSession == null ||
                nativeTarget == null || actorAndSessionStillCurrent == null ||
                admitProfileBody == null) return false;

            failure = ReturningCharacterInstallFailure.CampaignMismatch;
            if (expectedHead.CampaignId != campaignId) return false;
            failure = ReturningCharacterInstallFailure.OwnerMismatch;
            if (!preparation.IsBoundTo(exactOwner, campaignId, expectedHead))
                return false;

            failure = ReturningCharacterInstallFailure.SessionNotCurrent;
            if (!TryCheckLiveness(actorAndSessionStillCurrent)) return false;

            failure = ReturningCharacterInstallFailure.FrameUnavailable;
            byte[] exactBytes;
            try { exactBytes = preparation.GetCharacterBytes(); }
            catch (Exception) { return false; }
            failure = ReturningCharacterInstallFailure.FrameMismatch;
            if (!CampaignCharacterRecordCodec.TryDecodeOpaque(exactBytes,
                    out CampaignCharacterRecordFrame frame, out _) || frame == null)
                return false;
            failure = ReturningCharacterInstallFailure.ActorMismatch;
            if (frame.SteamId != authenticatedSteamId ||
                frame.CharacterRevision != preparation.CharacterRevision)
                return false;

            failure = ReturningCharacterInstallFailure.UnsupportedFrameVersion;
            if (!CampaignCharacterRecordCodec.IsSupportedEncodingVersion(
                    frame.EncodingVersion)) return false;
            failure = ReturningCharacterInstallFailure.UnsupportedProfileFormat;
            if (!CampaignCharacterRecordCodec.IsSupportedProfileFormatVersion(
                    frame.ProfileFormatVersion)) return false;

            byte[] body = frame.GetProfileBody();
            bool admitted;
            failure = ReturningCharacterInstallFailure.SessionNotCurrent;
            if (!TryCheckLiveness(actorAndSessionStillCurrent)) return false;
            failure = ReturningCharacterInstallFailure.ProfileAdmissionFailed;
            try
            {
                admitted = admitProfileBody(frame.SteamId,
                    frame.CharacterRevision, frame.ProfileFormatVersion,
                    (byte[])body.Clone());
            }
            catch (Exception)
            {
                return false;
            }
            failure = ReturningCharacterInstallFailure.ProfileAdmissionRefused;
            if (!admitted) return false;

            failure = ReturningCharacterInstallFailure.SessionNotCurrent;
            if (!TryCheckLiveness(actorAndSessionStillCurrent)) return false;
            failure = ReturningCharacterInstallFailure.Superseded;
            if (!preparation.IsBoundTo(exactOwner, campaignId, expectedHead) ||
                !preparation.IsCurrent()) return false;
            failure = ReturningCharacterInstallFailure.SessionNotCurrent;
            if (!TryCheckLiveness(actorAndSessionStillCurrent)) return false;
            failure = ReturningCharacterInstallFailure.Superseded;
            if (!preparation.IsBoundTo(exactOwner, campaignId, expectedHead))
                return false;

            admission = new ReturningCharacterInstallAdmission(preparation,
                exactOwner, nativeTarget, campaignId, expectedHead, acceptedSession,
                frame.SteamId, frame.CharacterRevision, frame.ProfileFormatVersion,
                frame.EncodingVersion, exactBytes, body,
                actorAndSessionStillCurrent);
            failure = ReturningCharacterInstallFailure.None;
            return true;
        }

        private static bool TryCheckLiveness(Func<bool> callback)
        {
            try { return callback != null && callback(); }
            catch (Exception) { return false; }
        }
    }

    internal delegate bool ReturningProfileBodyAdmission(ulong steamId,
        ulong characterRevision, ushort profileFormatVersion, byte[] profileBody);
}
