using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Failure classifications for passive capsule sidecar structure and exact
    /// content comparisons. None of these results grants install or mutation authority.
    /// </summary>
    public enum CampaignCharacterCapsuleSidecarFailure
    {
        None,
        InvalidContainer,
        InvalidOwner,
        InvalidRevision,
        InvalidIdentity,
        InvalidDigest,
        InvalidLocator,
        TooManyRecords,
        TooManyBytes,
        NonCanonicalOrder,
        DuplicateReceipt,
        DuplicateArtifact,
        DuplicateProjection,
        DuplicateLocator,
        RevisionMismatch,
        BodyDigestMismatch,
        MissingEvent,
        EventDigestMismatch,
        ArtifactMissing,
        ArtifactNotCurrent,
        ProjectionMismatch
    }

    /// <summary>
    /// One passive copy of a personal grant-delivery receipt. Its event digest
    /// is not admitted against campaign obligations until
    /// <see cref="CampaignCharacterCapsuleGrantReceipts.TryValidateAgainstLedger"/>
    /// is called with the exact ledger selected by a typed checkpoint reader.
    /// </summary>
    public sealed class CampaignCharacterCapsuleGrantReceipt
    {
        private readonly byte[] eventDigest;

        private CampaignCharacterCapsuleGrantReceipt(ulong actorSteamId,
            Guid originCampaignId, Guid eventId, byte[] ownedEventDigest,
            ulong resultingCharacterRevision)
        {
            ActorSteamId = actorSteamId;
            OriginCampaignId = originCampaignId;
            EventId = eventId;
            eventDigest = ownedEventDigest;
            ResultingCharacterRevision = resultingCharacterRevision;
        }

        public ulong ActorSteamId { get; }
        public Guid OriginCampaignId { get; }
        public Guid EventId { get; }
        public ulong ResultingCharacterRevision { get; }
        public byte[] GetEventDigest() => (byte[])eventDigest.Clone();

        public static bool TryCreate(ulong actorSteamId, Guid originCampaignId,
            Guid eventId, byte[] eventDigest, ulong resultingCharacterRevision,
            out CampaignCharacterCapsuleGrantReceipt receipt,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            receipt = null;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidOwner;
            if (actorSteamId == 0UL) return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidIdentity;
            if (originCampaignId == Guid.Empty || eventId == Guid.Empty) return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidDigest;
            if (eventDigest == null || eventDigest.Length != DurableGrantRecordCodec.ChecksumBytes)
                return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidRevision;
            if (resultingCharacterRevision == 0UL) return false;
            receipt = new CampaignCharacterCapsuleGrantReceipt(actorSteamId,
                originCampaignId, eventId, (byte[])eventDigest.Clone(),
                resultingCharacterRevision);
            failure = CampaignCharacterCapsuleSidecarFailure.None;
            return true;
        }
    }

    /// <summary>
    /// Bounded passive receipt rows retained inside one exact personal capsule.
    /// This object proves only canonical structure, owner binding and revision
    /// bounds. It does not establish checkpoint membership or authorize delivery.
    /// </summary>
    public sealed class CampaignCharacterCapsuleGrantReceipts
    {
        public const int MaximumReceipts = CharacterGrantDeliveryReceipts.MaximumReceipts;
        private readonly CampaignCharacterCapsuleGrantReceipt[] receipts;

        private CampaignCharacterCapsuleGrantReceipts(ulong actorSteamId,
            ulong capsuleCharacterRevision,
            CampaignCharacterCapsuleGrantReceipt[] ownedReceipts)
        {
            ActorSteamId = actorSteamId;
            CapsuleCharacterRevision = capsuleCharacterRevision;
            receipts = ownedReceipts;
        }

        public ulong ActorSteamId { get; }
        public ulong CapsuleCharacterRevision { get; }
        public int Count => receipts.Length;
        public CampaignCharacterCapsuleGrantReceipt GetReceipt(int index) => receipts[index];

        public static CampaignCharacterCapsuleGrantReceipts CreateEmpty(
            ulong actorSteamId, ulong capsuleCharacterRevision)
        {
            if (actorSteamId == 0UL)
                throw new ArgumentOutOfRangeException(nameof(actorSteamId));
            if (capsuleCharacterRevision == 0UL)
                throw new ArgumentOutOfRangeException(nameof(capsuleCharacterRevision));
            return new CampaignCharacterCapsuleGrantReceipts(actorSteamId,
                capsuleCharacterRevision, new CampaignCharacterCapsuleGrantReceipt[0]);
        }

        /// <summary>
        /// Freezes caller rows once and validates their passive capsule structure.
        /// It intentionally does not claim that rows exist in a campaign ledger.
        /// </summary>
        public static bool TryCreatePassive(ulong actorSteamId,
            ulong capsuleCharacterRevision,
            IReadOnlyList<CampaignCharacterCapsuleGrantReceipt> sortedReceipts,
            out CampaignCharacterCapsuleGrantReceipts result,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            result = null;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidOwner;
            if (actorSteamId == 0UL) return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidRevision;
            if (capsuleCharacterRevision == 0UL) return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
            if (sortedReceipts == null) return false;

            int count;
            try { count = sortedReceipts.Count; }
            catch (Exception) { return false; }
            failure = CampaignCharacterCapsuleSidecarFailure.TooManyRecords;
            if (count < 0 || count > MaximumReceipts) return false;

            var frozen = new CampaignCharacterCapsuleGrantReceipt[count];
            try
            {
                for (int i = 0; i < frozen.Length; i++) frozen[i] = sortedReceipts[i];
            }
            catch (Exception)
            {
                failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                return false;
            }

            for (int i = 0; i < frozen.Length; i++)
            {
                CampaignCharacterCapsuleGrantReceipt current = frozen[i];
                if (current == null || current.ActorSteamId != actorSteamId ||
                    current.OriginCampaignId == Guid.Empty || current.EventId == Guid.Empty)
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.InvalidIdentity;
                    return false;
                }
                if (current.ResultingCharacterRevision == 0UL ||
                    current.ResultingCharacterRevision > capsuleCharacterRevision)
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.RevisionMismatch;
                    return false;
                }
                if (current.GetEventDigest().Length != DurableGrantRecordCodec.ChecksumBytes)
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.InvalidDigest;
                    return false;
                }
                if (i > 0)
                {
                    int order = CompareReceipt(frozen[i - 1], current);
                    if (order == 0)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.DuplicateReceipt;
                        return false;
                    }
                    if (order > 0)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.NonCanonicalOrder;
                        return false;
                    }
                }
            }

            result = new CampaignCharacterCapsuleGrantReceipts(actorSteamId,
                capsuleCharacterRevision, frozen);
            failure = CampaignCharacterCapsuleSidecarFailure.None;
            return true;
        }

        /// <summary>
        /// Copies receipts that were already created against a campaign ledger.
        /// The returned section remains passive and must be checked against the
        /// exact ledger selected for any later checkpoint admission.
        /// </summary>
        public static bool TryCopyFromValidatedReceipts(
            CharacterGrantDeliveryReceipts validatedReceipts,
            ulong capsuleCharacterRevision,
            out CampaignCharacterCapsuleGrantReceipts result,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            result = null;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
            if (validatedReceipts == null) return false;
            if (validatedReceipts.Count > MaximumReceipts)
            {
                failure = CampaignCharacterCapsuleSidecarFailure.TooManyRecords;
                return false;
            }
            var rows = new CampaignCharacterCapsuleGrantReceipt[validatedReceipts.Count];
            for (int i = 0; i < rows.Length; i++)
            {
                GrantDeliveryReceipt source = validatedReceipts.GetReceipt(i);
                if (source == null || !CampaignCharacterCapsuleGrantReceipt.TryCreate(
                        source.ActorSteamId, source.OriginCampaignId, source.EventId,
                        source.GetEventDigest(), source.ResultingCharacterRevision,
                        out rows[i], out failure)) return false;
            }
            return TryCreatePassive(validatedReceipts.ActorSteamId,
                capsuleCharacterRevision, rows, out result, out failure);
        }

        /// <summary>
        /// Verifies receipt event semantics against the supplied ledger. This is
        /// content validation only; it does not prove that either value belongs
        /// to the selected checkpoint or that a delivery may execute now.
        /// </summary>
        public bool TryValidateAgainstLedger(GrantEventLedger ledger,
            out CharacterGrantDeliveryReceipts validatedReceipts,
            out DurableGrantFailure failure)
        {
            validatedReceipts = null;
            failure = DurableGrantFailure.InvalidContainer;
            if (ledger == null) return false;
            var receiptsToValidate = new GrantDeliveryReceipt[receipts.Length];
            for (int i = 0; i < receipts.Length; i++)
            {
                CampaignCharacterCapsuleGrantReceipt row = receipts[i];
                if (!ledger.TryFind(row.OriginCampaignId, row.EventId,
                        out GrantEventRecord grant))
                {
                    failure = DurableGrantFailure.MissingEvent;
                    return false;
                }
                if (!DurableOperationEncoding.BytesEqual(row.GetEventDigest(),
                        grant.GetEventDigest()))
                {
                    failure = DurableGrantFailure.EventDigestMismatch;
                    return false;
                }
                if (!GrantDeliveryReceipt.TryCreate(row.ActorSteamId,
                        row.OriginCampaignId, row.EventId, row.GetEventDigest(),
                        row.ResultingCharacterRevision,
                        out receiptsToValidate[i], out failure)) return false;
            }
            return CharacterGrantDeliveryReceipts.TryCreate(ActorSteamId,
                receiptsToValidate, ledger, out validatedReceipts, out failure);
        }

        internal static int CompareReceipt(CampaignCharacterCapsuleGrantReceipt left,
            CampaignCharacterCapsuleGrantReceipt right)
        {
            int order = string.CompareOrdinal(left.OriginCampaignId.ToString("N"),
                right.OriginCampaignId.ToString("N"));
            return order != 0 ? order : string.CompareOrdinal(left.EventId.ToString("N"),
                right.EventId.ToString("N"));
        }
    }

    /// <summary>
    /// One passive exact artifact projection locator inside the profile body
    /// named by its enclosing capsule section. It never authorizes deletion,
    /// re-creation, transfer or live Item-reference use.
    /// </summary>
    public sealed class CampaignCharacterArtifactProjectionRow
    {
        private readonly byte[] itemPayloadDigest;

        private CampaignCharacterArtifactProjectionRow(ArtifactKey key,
            ulong custodyRevision, Guid projectionId, byte[] ownedItemPayloadDigest,
            string exactNodeLocator)
        {
            Key = key;
            CustodyRevision = custodyRevision;
            ProjectionId = projectionId;
            itemPayloadDigest = ownedItemPayloadDigest;
            ExactNodeLocator = exactNodeLocator;
        }

        public ArtifactKey Key { get; }
        public ulong CustodyRevision { get; }
        public Guid ProjectionId { get; }
        public string ExactNodeLocator { get; }
        public byte[] GetItemPayloadDigest() => (byte[])itemPayloadDigest.Clone();

        public static bool TryCreate(ArtifactKey key, ulong custodyRevision,
            Guid projectionId, byte[] itemPayloadDigest, string exactNodeLocator,
            out CampaignCharacterArtifactProjectionRow row,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            row = null;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidIdentity;
            if (key == null || key.OriginCampaignId == Guid.Empty || key.ArtifactId == Guid.Empty)
                return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidRevision;
            if (custodyRevision == 0UL) return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidIdentity;
            if (projectionId == Guid.Empty) return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidDigest;
            if (itemPayloadDigest == null ||
                itemPayloadDigest.Length != DurableOperationCodec.DigestBytes) return false;
            byte[] frozenDigest;
            try { frozenDigest = (byte[])itemPayloadDigest.Clone(); }
            catch (Exception) { return false; }
            if (!ArtifactProjectionBinding.IsNonzeroDigest(frozenDigest)) return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidLocator;
            if (!IsCanonicalLocator(exactNodeLocator)) return false;
            row = new CampaignCharacterArtifactProjectionRow(key, custodyRevision,
                projectionId, frozenDigest, exactNodeLocator);
            failure = CampaignCharacterCapsuleSidecarFailure.None;
            return true;
        }

        private static bool IsCanonicalLocator(string value)
        {
            if (string.IsNullOrEmpty(value) ||
                value.Length > ArtifactProjectionBinding.MaximumLocatorBytes) return false;
            for (int i = 0; i < value.Length; i++)
                if (value[i] < '\u0021' || value[i] > '\u007e') return false;
            return true;
        }
    }

    /// <summary>
    /// Bounded passive owner-profile projection rows. Header values bind rows to
    /// one actor, character revision and exact profile-body SHA-256. Admission
    /// still requires exact comparison with the selected campaign artifact ledger.
    /// </summary>
    public sealed class CampaignCharacterArtifactProjectionSection
    {
        public const int MaximumRows = ArtifactCustodyLedger.MaximumArtifacts;
        private readonly byte[] profileBodyDigest;
        private readonly CampaignCharacterArtifactProjectionRow[] rows;

        private CampaignCharacterArtifactProjectionSection(ulong ownerSteamId,
            ulong characterRevision, byte[] ownedProfileBodyDigest,
            CampaignCharacterArtifactProjectionRow[] ownedRows)
        {
            OwnerSteamId = ownerSteamId;
            CharacterRevision = characterRevision;
            profileBodyDigest = ownedProfileBodyDigest;
            rows = ownedRows;
        }

        public ulong OwnerSteamId { get; }
        public ulong CharacterRevision { get; }
        public int Count => rows.Length;
        public CampaignCharacterArtifactProjectionRow GetRow(int index) => rows[index];
        public byte[] GetProfileBodyDigest() => (byte[])profileBodyDigest.Clone();

        public static bool CreateEmpty(ulong ownerSteamId, ulong characterRevision,
            byte[] profileBodyDigest,
            out CampaignCharacterArtifactProjectionSection section,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            return TryCreatePassive(ownerSteamId, characterRevision, profileBodyDigest,
                new CampaignCharacterArtifactProjectionRow[0], out section, out failure);
        }

        public static bool TryCreatePassive(ulong ownerSteamId,
            ulong characterRevision, byte[] profileBodyDigest,
            IReadOnlyList<CampaignCharacterArtifactProjectionRow> sortedRows,
            out CampaignCharacterArtifactProjectionSection section,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            section = null;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidOwner;
            if (ownerSteamId == 0UL) return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidRevision;
            if (characterRevision == 0UL) return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidDigest;
            if (profileBodyDigest == null ||
                profileBodyDigest.Length != DurableOperationCodec.DigestBytes) return false;
            byte[] frozenProfileBodyDigest;
            try { frozenProfileBodyDigest = (byte[])profileBodyDigest.Clone(); }
            catch (Exception) { return false; }
            if (!ArtifactProjectionBinding.IsNonzeroDigest(frozenProfileBodyDigest)) return false;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
            if (sortedRows == null) return false;

            int count;
            try { count = sortedRows.Count; }
            catch (Exception) { return false; }
            failure = CampaignCharacterCapsuleSidecarFailure.TooManyRecords;
            if (count < 0 || count > MaximumRows) return false;
            var frozen = new CampaignCharacterArtifactProjectionRow[count];
            try
            {
                for (int i = 0; i < frozen.Length; i++) frozen[i] = sortedRows[i];
            }
            catch (Exception)
            {
                failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                return false;
            }

            var projections = new HashSet<Guid>();
            var locators = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < frozen.Length; i++)
            {
                CampaignCharacterArtifactProjectionRow current = frozen[i];
                if (current == null || current.Key == null ||
                    current.Key.OriginCampaignId == Guid.Empty || current.Key.ArtifactId == Guid.Empty ||
                    current.CustodyRevision == 0UL || current.ProjectionId == Guid.Empty)
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.InvalidIdentity;
                    return false;
                }
                if (!ArtifactProjectionBinding.IsNonzeroDigest(current.GetItemPayloadDigest()))
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.InvalidDigest;
                    return false;
                }
                if (string.IsNullOrEmpty(current.ExactNodeLocator) ||
                    current.ExactNodeLocator.Length > ArtifactProjectionBinding.MaximumLocatorBytes)
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.InvalidLocator;
                    return false;
                }
                if (i > 0)
                {
                    int order = frozen[i - 1].Key.CompareTo(current.Key);
                    if (order == 0)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.DuplicateArtifact;
                        return false;
                    }
                    if (order > 0)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.NonCanonicalOrder;
                        return false;
                    }
                }
                if (!projections.Add(current.ProjectionId))
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.DuplicateProjection;
                    return false;
                }
                if (!locators.Add(current.ExactNodeLocator))
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.DuplicateLocator;
                    return false;
                }
            }

            section = new CampaignCharacterArtifactProjectionSection(ownerSteamId,
                characterRevision, frozenProfileBodyDigest, frozen);
            failure = CampaignCharacterCapsuleSidecarFailure.None;
            return true;
        }

        /// <summary>
        /// Builds passive rows from the currently matching carried records for
        /// one exact frozen profile body. Any stale revision or body digest is a
        /// refusal; no prior locator or equal payload is treated as recovery proof.
        /// </summary>
        public static bool TryCaptureCurrentOwnerProjections(
            ArtifactCustodyLedger ledger, ulong ownerSteamId,
            ulong characterRevision, byte[] exactProfileBody,
            out CampaignCharacterArtifactProjectionSection section,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            section = null;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
            if (ledger == null || exactProfileBody == null || exactProfileBody.Length == 0 ||
                (ulong)exactProfileBody.Length > CheckpointManifest.MaxCharacterBytes) return false;
            if (ownerSteamId == 0UL)
            {
                failure = CampaignCharacterCapsuleSidecarFailure.InvalidOwner;
                return false;
            }
            if (characterRevision == 0UL)
            {
                failure = CampaignCharacterCapsuleSidecarFailure.InvalidRevision;
                return false;
            }

            byte[] body = (byte[])exactProfileBody.Clone();
            byte[] bodyDigest;
            using (SHA256 algorithm = SHA256.Create()) bodyDigest = algorithm.ComputeHash(body);
            var captured = new List<CampaignCharacterArtifactProjectionRow>();
            for (int i = 0; i < ledger.ArtifactCount; i++)
            {
                ArtifactCustodyRecord record = ledger.GetArtifact(i);
                if (record.Custody != ArtifactCustodyKind.Carried || record.Projection == null ||
                    record.Projection.Domain != ArtifactProjectionDomain.OwnerProfile ||
                    record.Projection.OwnerActorSteamId != ownerSteamId) continue;
                if (record.Projection.OwnerCharacterRevision != characterRevision)
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.RevisionMismatch;
                    return false;
                }
                if (!DurableOperationEncoding.BytesEqual(
                        record.Projection.GetContainerDigest(), bodyDigest))
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.BodyDigestMismatch;
                    return false;
                }
                if (!CampaignCharacterArtifactProjectionRow.TryCreate(record.Key,
                        record.CustodyRevision, record.Projection.ProjectionId,
                        record.GetItemPayloadDigest(), record.Projection.Locator,
                        out CampaignCharacterArtifactProjectionRow row, out failure))
                    return false;
                captured.Add(row);
            }
            return TryCreatePassive(ownerSteamId, characterRevision, bodyDigest,
                captured, out section, out failure);
        }

        /// <summary>
        /// Compares every row to one exact current artifact ledger projection.
        /// Stale/revoked rows fail closed; this does not issue a deletion or
        /// recovery permit and cannot establish the selected checkpoint itself.
        /// </summary>
        public bool TryValidateAgainstLedger(ArtifactCustodyLedger ledger,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
            if (ledger == null) return false;
            var records = new Dictionary<ArtifactKey, ArtifactCustodyRecord>();
            var currentOwnerArtifacts = new HashSet<ArtifactKey>();
            for (int i = 0; i < ledger.ArtifactCount; i++)
            {
                ArtifactCustodyRecord record = ledger.GetArtifact(i);
                records.Add(record.Key, record);
                ArtifactProjectionBinding projection = record.Projection;
                if (record.Custody == ArtifactCustodyKind.Carried && projection != null &&
                    projection.Domain == ArtifactProjectionDomain.OwnerProfile &&
                    projection.OwnerActorSteamId == OwnerSteamId)
                {
                    if (projection.OwnerCharacterRevision != CharacterRevision)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.RevisionMismatch;
                        return false;
                    }
                    if (!DurableOperationEncoding.BytesEqual(
                            projection.GetContainerDigest(), profileBodyDigest))
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.BodyDigestMismatch;
                        return false;
                    }
                    currentOwnerArtifacts.Add(record.Key);
                }
            }
            if (currentOwnerArtifacts.Count != rows.Length)
            {
                failure = CampaignCharacterCapsuleSidecarFailure.ArtifactMissing;
                return false;
            }

            for (int i = 0; i < rows.Length; i++)
            {
                CampaignCharacterArtifactProjectionRow row = rows[i];
                if (!records.TryGetValue(row.Key, out ArtifactCustodyRecord record))
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.ArtifactMissing;
                    return false;
                }
                ArtifactProjectionBinding projection = record.Projection;
                if (record.Custody != ArtifactCustodyKind.Carried || projection == null ||
                    projection.Domain != ArtifactProjectionDomain.OwnerProfile ||
                    projection.OwnerActorSteamId != OwnerSteamId ||
                    projection.OwnerCharacterRevision != CharacterRevision ||
                    record.CustodyRevision != row.CustodyRevision)
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.ArtifactNotCurrent;
                    return false;
                }
                if (projection.ProjectionId != row.ProjectionId ||
                    !string.Equals(projection.Locator, row.ExactNodeLocator,
                        StringComparison.Ordinal) ||
                    !DurableOperationEncoding.BytesEqual(projection.GetContainerDigest(),
                        profileBodyDigest) ||
                    !DurableOperationEncoding.BytesEqual(record.GetItemPayloadDigest(),
                        row.GetItemPayloadDigest()))
                {
                    failure = CampaignCharacterCapsuleSidecarFailure.ProjectionMismatch;
                    return false;
                }
            }
            failure = CampaignCharacterCapsuleSidecarFailure.None;
            return true;
        }
    }
}
