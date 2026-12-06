using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Checks a complete candidate against the exact parent manifest and the
    /// caller's independently frozen roster/prepared records. This is selection
    /// validation, not preparation authority, ledger semantics, or a disk CAS.
    /// </summary>
    public static class CheckpointManifestSelection
    {
        public static bool TryValidate(CheckpointManifest candidate, CheckpointManifest parent,
            CampaignRevisionReference expectedParent, CampaignRevisionReference currentParent,
            IList<ulong> frozenActiveRoster, IList<CheckpointCharacterReference> preparedActiveRecords,
            out CheckpointManifestFailure failure)
        {
            failure = CheckpointManifestFailure.MalformedPayload;
            try
            {
                if (candidate == null)
                {
                    failure = CheckpointManifestFailure.MissingManifest;
                    return false;
                }
                if (!TryValidateParent(candidate, parent, expectedParent, currentParent, out failure))
                    return false;
                if (!TryValidateHistoryTransition(candidate, parent, expectedParent, out failure))
                    return false;
                if (!CheckpointManifest.TryFreezeRoster(frozenActiveRoster, out var active, out failure))
                    return false;
                if (active.Length != candidate.ActivePlayerCount)
                {
                    failure = CheckpointManifestFailure.RosterMismatch;
                    return false;
                }
                for (int i = 0; i < active.Length; i++)
                    if (active[i] != candidate.GetActivePlayer(i))
                    {
                        failure = CheckpointManifestFailure.RosterMismatch;
                        return false;
                    }
                if (preparedActiveRecords == null || preparedActiveRecords.Count < active.Length)
                {
                    failure = CheckpointManifestFailure.MissingPreparedCharacter;
                    return false;
                }
                if (preparedActiveRecords.Count > active.Length)
                {
                    failure = CheckpointManifestFailure.UnexpectedPreparedCharacter;
                    return false;
                }
                if (!CheckpointManifest.TryFreezeCharacters(preparedActiveRecords, out var prepared, out failure))
                    return false;
                if (prepared.Length != active.Length)
                {
                    failure = CheckpointManifestFailure.RosterMismatch;
                    return false;
                }
                for (int i = 0; i < active.Length; i++)
                {
                    if (prepared[i].SteamId != active[i])
                    {
                        failure = CheckpointManifestFailure.MissingPreparedCharacter;
                        return false;
                    }
                    if (!candidate.TryGetCharacter(active[i], out var installed) || !installed.Equals(prepared[i]))
                    {
                        failure = CheckpointManifestFailure.CharacterContentMismatch;
                        return false;
                    }
                }

                // Every enrolled character survives, even if absent this time.
                if (parent != null)
                    for (int i = 0; i < parent.CharacterCount; i++)
                        if (!candidate.TryGetCharacter(parent.GetCharacter(i).SteamId, out _))
                        {
                            failure = CheckpointManifestFailure.MissingRetainedCharacter;
                            return false;
                        }
                for (int i = 0; i < candidate.CharacterCount; i++)
                {
                    var character = candidate.GetCharacter(i);
                    CheckpointCharacterReference previous = null;
                    if (parent != null) parent.TryGetCharacter(character.SteamId, out previous);
                    bool isActive = Array.BinarySearch(active, character.SteamId) >= 0;
                    if (previous == null)
                    {
                        if (!isActive)
                        {
                            failure = CheckpointManifestFailure.UnknownOfflineCharacter;
                            return false;
                        }
                        if (character.Revision != 1)
                        {
                            failure = CheckpointManifestFailure.CharacterRevisionMismatch;
                            return false;
                        }
                    }
                    else if (isActive)
                    {
                        if (previous.Revision == ulong.MaxValue || character.Revision != previous.Revision + 1)
                        {
                            failure = CheckpointManifestFailure.CharacterRevisionMismatch;
                            return false;
                        }
                    }
                    else if (!character.Equals(previous))
                    {
                        failure = CheckpointManifestFailure.CharacterContentMismatch;
                        return false;
                    }
                }
                failure = CheckpointManifestFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointManifestFailure.MalformedPayload;
                return false;
            }
        }

        /// <summary>
        /// Independently validates the history-version transition before a new
        /// campaign head is advanced. Callers must still perform their own
        /// current-head compare-and-swap and recovery validation.
        /// </summary>
        public static bool TryValidateHistoryTransition(CheckpointManifest candidate,
            CheckpointManifest parent, CampaignRevisionReference expectedParent,
            out CheckpointManifestFailure failure)
        {
            failure = CheckpointManifestFailure.HistoryTransitionMismatch;
            if (candidate == null)
            {
                failure = CheckpointManifestFailure.MissingManifest;
                return false;
            }
            if (candidate.EncodingVersion != CheckpointManifestCodec.Version &&
                candidate.EncodingVersion != CheckpointManifestCodec.HistoryVersion &&
                candidate.EncodingVersion != CheckpointManifestCodec.BootstrapVersion &&
                candidate.EncodingVersion != CheckpointManifestCodec.RootDigestVersion)
            {
                failure = CheckpointManifestFailure.UnsupportedVersion;
                return false;
            }
            // A successor may not drop the native root-member digest set of its parent.
            // Dropping it would silently skip the install-time recomputation (WP-11 S3).
            if (parent != null && parent.HasRootMemberDigests && !candidate.HasRootMemberDigests)
            {
                failure = CheckpointManifestFailure.RootDigestDowngrade;
                return false;
            }

            CampaignLineage lineage = candidate.Lineage;
            if (lineage == null) return false;
            CheckpointBootstrapPurpose candidatePurpose = candidate.BootstrapPurpose;
            CheckpointBootstrapPurpose parentPurpose = parent?.BootstrapPurpose;
            if (candidatePurpose != null)
            {
                if (candidatePurpose.Phase == CheckpointBootstrapPhase.FreshEnrollmentBase)
                {
                    if (parent != null || expectedParent != null ||
                        lineage.Kind != CampaignLineageKind.NewCampaign || lineage.Revision != 1)
                    {
                        failure = CheckpointManifestFailure.BootstrapTransitionMismatch;
                        return false;
                    }
                    return ValidateResetHistory(candidate, out failure);
                }
                if (candidatePurpose.Phase == CheckpointBootstrapPhase.EnrollmentComplete)
                    return TryValidateBootstrapCompletion(candidate, parent,
                        expectedParent, out failure);
                failure = CheckpointManifestFailure.BootstrapTransitionMismatch;
                return false;
            }
            if (parentPurpose?.Phase == CheckpointBootstrapPhase.FreshEnrollmentBase)
            {
                failure = CheckpointManifestFailure.BootstrapTransitionMismatch;
                return false;
            }
            if (lineage.Kind == CampaignLineageKind.NewCampaign)
            {
                if (parent != null || expectedParent != null || lineage.Parent != null || lineage.Revision != 1)
                    return false;
                return ValidateResetHistory(candidate, out failure);
            }
            if (parent == null || expectedParent == null || lineage.Parent == null ||
                !CheckpointManifestCodec.TryGetReference(parent,
                    out CampaignRevisionReference actualParent, out _) || !actualParent.Equals(expectedParent) ||
                !lineage.Parent.Equals(expectedParent)) return false;

            if (lineage.Kind == CampaignLineageKind.Continue)
            {
                if (lineage.CampaignId != expectedParent.CampaignId ||
                    expectedParent.Revision == ulong.MaxValue ||
                    lineage.Revision != expectedParent.Revision + 1) return false;
            }
            else if (lineage.Kind == CampaignLineageKind.Fork)
            {
                if (lineage.CampaignId == expectedParent.CampaignId || lineage.Revision != 1) return false;
            }
            else return false;

            if (!candidate.HasHistory)
            {
                if (parent.HasHistory)
                {
                    failure = CheckpointManifestFailure.HistoryDowngrade;
                    return false;
                }
                failure = CheckpointManifestFailure.None;
                return true;
            }

            if (lineage.Kind == CampaignLineageKind.Fork)
                return ValidateResetHistory(candidate, out failure);
            if (parent.HasHistory)
            {
                // Bootstrap completion uses frame v3 to bind its fixed purpose.
                // Its next ordinary continuation resumes the unchanged v2
                // frontier, appending the exact H2 manifest reference.
                if (parentPurpose?.Phase == CheckpointBootstrapPhase.EnrollmentComplete &&
                    !candidate.IsPlainHistory)
                {
                    failure = CheckpointManifestFailure.HistoryDowngrade;
                    return false;
                }
                if (candidate.HistoryStartRevision != parent.HistoryStartRevision ||
                    candidate.HistoryFrontier == null || parent.HistoryFrontier == null ||
                    !parent.HistoryFrontier.TryAppend(expectedParent,
                        out CheckpointHistoryFrontier expectedFrontier, out _, out _) ||
                    !candidate.HistoryFrontier.Equals(expectedFrontier)) return false;
                failure = CheckpointManifestFailure.None;
                return true;
            }

            // The first v2 continuation after a v1 manifest begins a new bounded
            // segment at its own revision. The v1 prefix remains legacy evidence.
            if (candidate.HistoryStartRevision != lineage.Revision ||
                candidate.HistoryFrontier == null || candidate.HistoryFrontier.LeafCount != 0 ||
                candidate.HistoryFrontier.PeakCount != 0) return false;
            failure = CheckpointManifestFailure.None;
            return true;
        }

        private static bool TryValidateBootstrapCompletion(CheckpointManifest candidate,
            CheckpointManifest parent, CampaignRevisionReference expectedParent,
            out CheckpointManifestFailure failure)
        {
            failure = CheckpointManifestFailure.BootstrapTransitionMismatch;
            CheckpointBootstrapPurpose purpose = candidate?.BootstrapPurpose;
            CheckpointBootstrapPurpose parentPurpose = parent?.BootstrapPurpose;
            CampaignLineage lineage = candidate?.Lineage;
            if (candidate == null || parent == null || purpose == null || parentPurpose == null ||
                purpose.Phase != CheckpointBootstrapPhase.EnrollmentComplete ||
                parentPurpose.Phase != CheckpointBootstrapPhase.FreshEnrollmentBase ||
                lineage == null || lineage.Kind != CampaignLineageKind.Continue ||
                lineage.Revision != 2 || expectedParent == null || lineage.Parent == null ||
                !lineage.Parent.Equals(expectedParent) ||
                !CheckpointManifestCodec.TryGetReference(parent,
                    out CampaignRevisionReference actualParent, out _) ||
                !actualParent.Equals(expectedParent) ||
                !SameBootstrapIdentity(purpose, parentPurpose) ||
                !IsBootstrapEncoding(candidate.EncodingVersion) ||
                !IsBootstrapEncoding(parent.EncodingVersion) ||
                candidate.HistoryStartRevision != 1 || parent.HistoryStartRevision != 1 ||
                candidate.HistoryFrontier == null || parent.HistoryFrontier == null ||
                !parent.HistoryFrontier.TryAppend(expectedParent,
                    out CheckpointHistoryFrontier expectedFrontier, out _, out _) ||
                !candidate.HistoryFrontier.Equals(expectedFrontier)) return false;
            failure = CheckpointManifestFailure.None;
            return true;
        }

        // A bootstrap purpose is bound by version 3, or by version 4 with the presence byte set.
        private static bool IsBootstrapEncoding(byte encodingVersion) =>
            encodingVersion == CheckpointManifestCodec.BootstrapVersion ||
            encodingVersion == CheckpointManifestCodec.RootDigestVersion;

        private static bool SameBootstrapIdentity(CheckpointBootstrapPurpose left,
            CheckpointBootstrapPurpose right)
        {
            if (left == null || right == null || left.BootstrapId != right.BootstrapId ||
                left.HostSteamId != right.HostSteamId ||
                left.AcceptedRosterCount != right.AcceptedRosterCount) return false;
            for (int i = 0; i < left.AcceptedRosterCount; i++)
                if (left.GetAcceptedRosterMember(i) != right.GetAcceptedRosterMember(i)) return false;
            return true;
        }

        private static bool ValidateResetHistory(CheckpointManifest candidate,
            out CheckpointManifestFailure failure)
        {
            failure = CheckpointManifestFailure.HistoryTransitionMismatch;
            if (!candidate.HasHistory)
            {
                failure = CheckpointManifestFailure.None;
                return true;
            }
            if (candidate.HistoryStartRevision != 1 || candidate.HistoryFrontier == null ||
                candidate.HistoryFrontier.LeafCount != 0 || candidate.HistoryFrontier.PeakCount != 0)
                return false;
            failure = CheckpointManifestFailure.None;
            return true;
        }

        private static bool TryValidateParent(CheckpointManifest candidate, CheckpointManifest parent,
            CampaignRevisionReference expected, CampaignRevisionReference current,
            out CheckpointManifestFailure failure)
        {
            failure = CheckpointManifestFailure.ParentMismatch;
            if (candidate.Lineage.Kind == CampaignLineageKind.NewCampaign)
            {
                if (parent != null || expected != null || current != null) return false;
                failure = CheckpointManifestFailure.None;
                return true;
            }
            if (parent == null || expected == null || current == null ||
                !CheckpointManifestCodec.TryGetReference(parent, out var actual, out _) || !actual.Equals(expected))
                return false;
            bool valid = candidate.Lineage.Kind == CampaignLineageKind.Continue
                ? CampaignLineagePolicy.TryValidateContinuation(expected, current, candidate.Lineage, out _)
                : CampaignLineagePolicy.TryValidateFork(expected, current, candidate.Lineage, out _);
            if (!valid) return false;
            failure = CheckpointManifestFailure.None;
            return true;
        }
    }
}
