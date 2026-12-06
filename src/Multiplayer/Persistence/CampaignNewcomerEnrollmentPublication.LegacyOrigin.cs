using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal static partial class CampaignNewcomerEnrollmentPublication
    {
        /// <summary>
        /// Reads newcomer facts with one optional caller-supplied portable
        /// legacy-origin record in addition to any record transported into the
        /// receiving machine's own portable store. A receiver whose legacy
        /// claim/catalog is missing can still refuse a roster member the converted
        /// campaign's origin record named, instead of treating that person as a
        /// genuine newcomer. The bytes are content evidence; this method writes
        /// nothing and grants no enrollment or publication authority.
        /// </summary>
        internal static bool TryReadNewcomerBaseFactsWithLegacyOrigin(
            string catalogRoot, Guid campaignId, Guid storeId, ulong selectionGeneration,
            CampaignRevisionReference expectedHead, IReadOnlyList<ulong> sessionRoster,
            ulong sessionHostSteamId, NewcomerStartPointSource startPointSource,
            byte[] legacyOriginEvidence, ICheckpointPublicationFiles files,
            out NewcomerBaseFacts facts, out string refusal,
            out bool knownLegacyAwaitingImport)
            => TryReadNewcomerBaseFactsCore(catalogRoot, campaignId, storeId,
                selectionGeneration, expectedHead, sessionRoster, sessionHostSteamId,
                startPointSource, legacyOriginEvidence, files, out facts, out refusal,
                out knownLegacyAwaitingImport);

        /// <summary>
        /// The receiving machine's production-facing form: no caller-supplied
        /// frame is needed; the exact portable record transported into
        /// <see cref="LegacyCampaignOriginPortableStore"/> is read and checked.
        /// A missing record leaves ordinary enrollment unchanged; an unreadable,
        /// foreign or non-ancestor record refuses the named member.
        /// </summary>
        internal static bool TryReadNewcomerBaseFactsWithPortedLegacyOrigin(
            string catalogRoot, Guid campaignId, Guid storeId, ulong selectionGeneration,
            CampaignRevisionReference expectedHead, IReadOnlyList<ulong> sessionRoster,
            ulong sessionHostSteamId, NewcomerStartPointSource startPointSource,
            ICheckpointPublicationFiles files, out NewcomerBaseFacts facts,
            out string refusal, out bool knownLegacyAwaitingImport)
            => TryReadNewcomerBaseFactsCore(catalogRoot, campaignId, storeId,
                selectionGeneration, expectedHead, sessionRoster, sessionHostSteamId,
                startPointSource, null, files, out facts, out refusal,
                out knownLegacyAwaitingImport);

        private static bool TryReadNewcomerBaseFactsCore(
            string catalogRoot, Guid campaignId, Guid storeId, ulong selectionGeneration,
            CampaignRevisionReference expectedHead, IReadOnlyList<ulong> sessionRoster,
            ulong sessionHostSteamId, NewcomerStartPointSource startPointSource,
            byte[] legacyOriginEvidence, ICheckpointPublicationFiles files,
            out NewcomerBaseFacts facts, out string refusal,
            out bool knownLegacyAwaitingImport)
        {
            facts = null;
            knownLegacyAwaitingImport = false;
            refusal = "the selected campaign could not be checked for newcomers";
            if (string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty ||
                storeId == Guid.Empty || selectionGeneration == 0UL || files == null ||
                startPointSource == null ||
                expectedHead == null || expectedHead.CampaignId != campaignId ||
                sessionHostSteamId == 0UL || sessionRoster == null ||
                !TryCanonicalRoster(sessionRoster, out ulong[] roster) ||
                Array.BinarySearch(roster, sessionHostSteamId) < 0)
                return false;
            CheckpointCommittedSnapshot snapshot = null;
            try
            {
                if (!ActiveCampaignSelectionStore.TryReadSelection(catalogRoot, campaignId,
                        files, out ActiveCampaignSelectionRecord selection, out _) ||
                    selection == null || selection.StoreId != storeId ||
                    selection.Generation != selectionGeneration ||
                    !TryResolveStore(catalogRoot, selection, expectedHead,
                        out string storeRoot) ||
                    !CheckpointPublicationStore.TryReadHead(storeRoot, campaignId,
                        out CampaignRevisionReference head, out _) ||
                    head == null || !head.Equals(expectedHead))
                    return Refuse("the campaign is no longer selected at exactly this head",
                        out refusal);
                if (!CheckpointPublicationStore.TryOpenCommitted(storeRoot, head, files,
                        out snapshot, out _) || snapshot == null)
                    return Refuse("the campaign head could not be read", out refusal);
                if (!TryGetNeverEnrolled(snapshot.Manifest, roster, out ulong[] newcomers))
                    return Refuse("the session roster could not be compared with the campaign",
                        out refusal);
                if (newcomers.Length == 0)
                {
                    facts = new NewcomerBaseFacts(catalogRoot, selection, head, 0UL, null,
                        roster, newcomers);
                    refusal = string.Empty;
                    return true;
                }
                if (!TryCheckKnownLegacyAwaitingImport(catalogRoot, selection, head,
                        snapshot, newcomers, files, out knownLegacyAwaitingImport,
                        out string legacyRefusal))
                    return Refuse(legacyRefusal, out refusal);
                if (knownLegacyAwaitingImport)
                {
                    refusal = "a known legacy roster member has no imported personal keeper; fresh enrollment is refused";
                    return false;
                }
                if (!TryCheckPortableLegacyOrigin(catalogRoot, campaignId, storeRoot,
                        head, newcomers, legacyOriginEvidence, files,
                        out bool knownPortableLegacy, out string originRefusal))
                {
                    knownLegacyAwaitingImport = knownPortableLegacy;
                    return Refuse(originRefusal, out refusal);
                }
                if (knownPortableLegacy)
                {
                    knownLegacyAwaitingImport = true;
                    refusal = originRefusal;
                    return false;
                }
                if (!TryReadBaseInputs(head, snapshot, out BaseInputs inputs, out refusal))
                    return Refuse(string.IsNullOrEmpty(refusal)
                        ? "the campaign head could not be read" : refusal, out refusal);
                if (!inputs.Manifest.TryGetCharacter(sessionHostSteamId, out _))
                    return Refuse("the session host has no keeper in this campaign",
                        out refusal);
                if (!TryReadStartPoint(startPointSource, out NewcomerStartPoint startPoint,
                        out refusal))
                    return false;
                facts = new NewcomerBaseFacts(catalogRoot, selection, head,
                    inputs.SavedHost.SteamId, startPoint, roster, newcomers);
                refusal = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                facts = null;
                refusal = "newcomer detection failed safely: " + ex.GetType().Name;
                return false;
            }
            finally
            {
                try { snapshot?.Dispose(); }
                catch (Exception) { }
            }
        }

        /// <summary>
        /// A host-asserted origin record may only widen the refusal: when it names
        /// a session newcomer it must be an ancestor of the selected head, or the
        /// caller refuses safely. An unreadable or non-canonical record is treated
        /// as known legacy but unprovable, never as no evidence. A record that
        /// names no newcomer leaves ordinary enrollment unchanged.
        /// </summary>
        private static bool TryCheckPortableLegacyOrigin(string catalogRoot,
            Guid campaignId, string storeRoot, CampaignRevisionReference selectedHead,
            ulong[] newcomers, byte[] explicitBytes, ICheckpointPublicationFiles files,
            out bool knownLegacy, out string refusal)
        {
            knownLegacy = false;
            refusal = "the portable legacy origin evidence could not be checked";
            byte[] ported = null;
            if (!LegacyCampaignOriginPortableStore.TryRead(catalogRoot, campaignId, files,
                    out ported,
                    out LegacyCampaignOriginTransportFailure portedFailure))
            {
                if (portedFailure != LegacyCampaignOriginTransportFailure.Missing)
                {
                    knownLegacy = true;
                    refusal = "the transported portable legacy origin record could not be read";
                    return false;
                }
                ported = null;
            }
            bool hasExplicit = explicitBytes != null && explicitBytes.Length > 0;
            bool hasPorted = ported != null && ported.Length > 0;
            if (hasExplicit && hasPorted &&
                !LegacyConversionRecordBytes.SameBytes(explicitBytes, ported))
            {
                knownLegacy = true;
                refusal = "two different portable legacy origin records disagree";
                return false;
            }
            byte[] bytes = hasExplicit ? explicitBytes : ported;
            if (bytes == null || bytes.Length == 0)
            {
                refusal = string.Empty;
                return true;
            }
            if (!LegacyCampaignOriginEvidenceCodec.TryDecode(bytes,
                    out LegacyCampaignOriginEvidence evidence, out _) ||
                evidence == null || evidence.CampaignId != campaignId ||
                evidence.Roster == null || !evidence.Roster.Contains(evidence.HostSteamId))
            {
                knownLegacy = true;
                refusal = "the portable legacy origin evidence is not this campaign's";
                return false;
            }
            bool namesNewcomer = false;
            for (int index = 0; index < newcomers.Length; index++)
                if (evidence.ExplainsRosterMember(newcomers[index], evidence.HostSteamId))
                {
                    namesNewcomer = true;
                    break;
                }
            if (!namesNewcomer)
            {
                refusal = string.Empty;
                return true;
            }
            if (!TryProveSelectedHeadDescendsFrom(storeRoot, selectedHead, evidence.Second,
                    files))
            {
                knownLegacy = true;
                refusal = "the selected campaign's ancestry to the portable legacy origin record could not be proven";
                return false;
            }
            knownLegacy = true;
            refusal = "a portable legacy origin record names this roster member; fresh enrollment is refused until the legacy import is completed";
            return false;
        }

        /// <summary>
        /// Walks the selected store's exact committed lineage backwards. A missing
        /// container, a non-canonical manifest or a fork to another campaign ends
        /// the proof with a refusal; the walk is bounded and never guesses a link.
        /// </summary>
        internal static bool TryProveSelectedHeadDescendsFrom(string storeRoot,
            CampaignRevisionReference selectedHead, CampaignRevisionReference originHead,
            ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(storeRoot) || selectedHead == null ||
                originHead == null || files == null ||
                selectedHead.CampaignId != originHead.CampaignId ||
                selectedHead.Revision < originHead.Revision) return false;
            if (selectedHead.Equals(originHead)) return true;
            CampaignRevisionReference reference = selectedHead;
            bool requireCurrentHead = true;
            for (int hop = 0; hop < CampaignHeadChain.MaximumLinks; hop++)
            {
                if (reference == null || reference.CampaignId != originHead.CampaignId)
                    return false;
                if (!TryReadExactCommittedManifest(storeRoot, null, reference,
                        requireCurrentHead, files, out CheckpointManifest manifest) ||
                    manifest == null || manifest.Lineage == null ||
                    manifest.Lineage.CampaignId != reference.CampaignId ||
                    manifest.Lineage.Revision != reference.Revision ||
                    !CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference manifestReference, out _) ||
                    !manifestReference.Equals(reference)) return false;
                if (reference.Equals(originHead)) return true;
                reference = manifest.Lineage.Parent;
                requireCurrentHead = false;
            }
            return false;
        }
    }
}
