using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Binds personal grant delivery to the character capsule (the GKCR record
    /// frame) that is the one durable form of a character's revision.
    /// <para>
    /// <c>TryOpen</c> reads the parent capsule, which the caller must have
    /// proven to be the exact record the committed head's manifest holds for the
    /// authenticated actor (the host checkpoint member query hands it over
    /// already checked against its descriptor), validates its receipts against
    /// the ledger and opens a <see cref="DurableGrantRevisionTransaction"/> at
    /// the capsule's revision. <c>TryFrame</c> frames a captured
    /// <see cref="DurableGrantRevisionSnapshot"/> as the actor's one record at
    /// the next revision: the post-mutation profile body and the receipts that
    /// cover it are encoded together in a single frame, so they can never be
    /// stored apart. <c>TryBuildSidecars</c> is the same step for a serializer
    /// that frames the body itself, as the host's own checkpoint record does. Every receipt the parent held is kept with its original
    /// revision and digest; only this revision's deliveries are added, and only
    /// the actor's own record is read or produced. Nothing here writes a file,
    /// publishes a checkpoint, applies a reward or touches another character.
    /// </para>
    /// <para>
    /// Only version-2 and version-3 capsules are accepted. A version-1 frame has no receipt
    /// section, and treating it as an empty receipt set would re-grant history
    /// the legacy profile may already hold; legacy receipt adoption belongs to
    /// the save/profile migration. A version-3 parent also carries its immutable
    /// owner history through the exact-parent record writer. A parent that carries artifact projections
    /// is refused rather than guessed across revisions, as an enrollment
    /// re-frame and the host checkpoint record already do. The captured body
    /// must be a current-format (<c>CampaignCharacterRecordCodec.ProfileFormatVersion</c>)
    /// profile body produced by the native serializer.
    /// </para>
    /// </summary>
    public static class DurableGrantCharacterRecord
    {
        /// <summary>
        /// Opens a transaction for the actor from the exact campaign tip: the
        /// tip's parent head and its ledger (the head's events plus every
        /// durable pending append), which are bound to each other by the store.
        /// </summary>
        public static bool TryOpen(ulong authenticatedActor, CampaignGrantTip tip,
            byte[] parentCapsule, ulong sessionEpoch,
            out DurableGrantRevisionTransaction transaction,
            out DurableGrantRevisionFailure failure)
        {
            transaction = null;
            failure = DurableGrantRevisionFailure.InvalidContainer;
            if (tip == null) return false;
            return TryOpen(authenticatedActor, tip.ParentHead, tip.Ledger, parentCapsule,
                sessionEpoch, out transaction, out failure);
        }

        public static bool TryOpen(ulong authenticatedActor, CampaignRevisionReference head,
            GrantEventLedger ledger, byte[] parentCapsule, ulong sessionEpoch,
            out DurableGrantRevisionTransaction transaction,
            out DurableGrantRevisionFailure failure)
        {
            transaction = null;
            failure = DurableGrantRevisionFailure.InvalidContainer;
            if (head == null || ledger == null) return false;
            if (!TryReadParent(authenticatedActor, parentCapsule,
                    out CampaignCharacterRecordFrame parent, out failure)) return false;
            failure = DurableGrantRevisionFailure.InvalidReceipts;
            if (!parent.GrantReceipts.TryValidateAgainstLedger(ledger,
                    out CharacterGrantDeliveryReceipts validated, out _)) return false;
            return DurableGrantRevisionTransaction.TryOpen(authenticatedActor, head, ledger,
                validated, parent.CharacterRevision, sessionEpoch, out transaction,
                out failure);
        }

        /// <summary>
        /// Builds the version-2 sidecars of the actor's record at the snapshot's
        /// target revision for a serializer that frames the body itself, as the
        /// host's own checkpoint record does: the grant-aware replacement for
        /// carrying the parent's receipts unchanged. The parent must be the
        /// actor's capsule at the snapshot's base revision and every receipt it
        /// holds must survive with its original revision and digest; the rows
        /// added must be exactly this revision's deliveries at the target
        /// revision. <paramref name="freshBodyDigest"/> must be the digest of the
        /// very body the snapshot captured, so the receipts and the body the
        /// serializer encodes can only be the pair that was captured together.
        /// </summary>
        public static bool TryBuildSidecars(DurableGrantRevisionSnapshot snapshot,
            byte[] parentCapsule, byte[] freshBodyDigest,
            out CampaignCharacterCapsuleGrantReceipts receipts,
            out CampaignCharacterArtifactProjectionSection artifacts,
            out DurableGrantRevisionFailure failure)
        {
            receipts = null;
            artifacts = null;
            failure = DurableGrantRevisionFailure.InvalidContainer;
            if (snapshot == null || snapshot.Receipts == null || snapshot.Ledger == null ||
                freshBodyDigest == null) return false;
            ulong actor = snapshot.ActorSteamId;
            ulong target = snapshot.TargetCharacterRevision;
            if (!TryReadParent(actor, parentCapsule,
                    out CampaignCharacterRecordFrame parent, out failure)) return false;
            failure = DurableGrantRevisionFailure.ParentMismatch;
            if (parent.CharacterRevision != snapshot.BaseCharacterRevision) return false;

            failure = DurableGrantRevisionFailure.SnapshotMismatch;
            byte[] capturedDigest;
            using (SHA256 algorithm = SHA256.Create())
                capturedDigest = algorithm.ComputeHash(snapshot.GetProfileBody());
            if (!DurableOperationEncoding.BytesEqual(capturedDigest, freshBodyDigest))
                return false;
            CharacterGrantDeliveryReceipts held = snapshot.Receipts;
            if (held.ActorSteamId != actor) return false;
            var carried = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < parent.GrantReceipts.Count; i++)
            {
                CampaignCharacterCapsuleGrantReceipt before = parent.GrantReceipts.GetReceipt(i);
                carried.Add(Key(before.OriginCampaignId, before.EventId));
                if (!TryFindReceipt(held, before.OriginCampaignId, before.EventId,
                        out GrantDeliveryReceipt now) ||
                    now.ResultingCharacterRevision != before.ResultingCharacterRevision ||
                    !DurableOperationEncoding.BytesEqual(now.GetEventDigest(),
                        before.GetEventDigest())) return false;
            }
            int added = 0;
            for (int i = 0; i < held.Count; i++)
            {
                GrantDeliveryReceipt row = held.GetReceipt(i);
                if (carried.Contains(Key(row.OriginCampaignId, row.EventId))) continue;
                if (row.ResultingCharacterRevision != target) return false;
                added++;
            }
            if (added != snapshot.DeliveredCount) return false;
            for (int i = 0; i < snapshot.DeliveredCount; i++)
            {
                GrantEventRecord grant = snapshot.GetDelivered(i);
                if (grant == null ||
                    carried.Contains(Key(grant.OriginCampaignId, grant.EventId)) ||
                    !held.Contains(grant.OriginCampaignId, grant.EventId)) return false;
            }

            failure = DurableGrantRevisionFailure.EncodeFailed;
            if (!CampaignCharacterCapsuleGrantReceipts.TryCopyFromValidatedReceipts(held,
                    target, out CampaignCharacterCapsuleGrantReceipts rows, out _) ||
                !CampaignCharacterArtifactProjectionSection.CreateEmpty(actor, target,
                    freshBodyDigest, out CampaignCharacterArtifactProjectionSection section,
                    out _)) return false;
            receipts = rows;
            artifacts = section;
            failure = DurableGrantRevisionFailure.None;
            return true;
        }

        /// <summary>
        /// Frames the snapshot as the actor's record at the snapshot's target
        /// revision: <see cref="TryBuildSidecars"/> for the body the snapshot
        /// captured, encoded in one frame and checked against the snapshot's
        /// ledger. The frame carries the body and the receipts together; nothing
        /// is written.
        /// </summary>
        public static bool TryFrame(DurableGrantRevisionSnapshot snapshot,
            byte[] parentCapsule, out byte[] capsule,
            out CheckpointCharacterReference reference,
            out DurableGrantRevisionFailure failure)
        {
            capsule = null;
            reference = null;
            failure = DurableGrantRevisionFailure.InvalidContainer;
            if (snapshot == null || snapshot.Receipts == null || snapshot.Ledger == null)
                return false;
            ulong actor = snapshot.ActorSteamId;
            ulong target = snapshot.TargetCharacterRevision;
            byte[] body = snapshot.GetProfileBody();
            byte[] bodyDigest;
            using (SHA256 algorithm = SHA256.Create()) bodyDigest = algorithm.ComputeHash(body);
            if (!TryBuildSidecars(snapshot, parentCapsule, bodyDigest,
                    out CampaignCharacterCapsuleGrantReceipts rows,
                    out CampaignCharacterArtifactProjectionSection artifacts,
                    out failure)) return false;

            failure = DurableGrantRevisionFailure.EncodeFailed;
            if (!CampaignCharacterRecordCodec.TryEncodeCapsuleAdvancingExactParent(actor,
                    parentCapsule, target, CampaignCharacterRecordCodec.FormatOfProfileBody(body),
                    body, rows, artifacts, out CampaignCharacterRecordFrame frame, out _) ||
                frame == null) return false;

            byte[] encoded = frame.GetEncodedBytes();
            if (!CampaignCharacterRecordCodec.TryDecodeOpaque(encoded,
                    out CampaignCharacterRecordFrame decoded, out _) || decoded == null ||
                decoded.SteamId != actor || decoded.CharacterRevision != target ||
                decoded.GrantReceipts == null ||
                !decoded.GrantReceipts.TryValidateAgainstLedger(snapshot.Ledger, out _,
                    out _)) return false;
            if (!frame.TryGetBlobReference(out CheckpointBlobReference blob, out _) ||
                !CheckpointCharacterReference.TryCreate(actor, target, blob,
                    out CheckpointCharacterReference created, out _)) return false;

            capsule = encoded;
            reference = created;
            failure = DurableGrantRevisionFailure.None;
            return true;
        }

        /// <summary>
        /// Decodes the parent capsule and refuses everything this layer will
        /// not carry: a missing or version-1 frame, another character's frame
        /// and a frame with artifact projections.
        /// </summary>
        private static bool TryReadParent(ulong actor, byte[] parentCapsule,
            out CampaignCharacterRecordFrame parent, out DurableGrantRevisionFailure failure)
        {
            parent = null;
            failure = DurableGrantRevisionFailure.InvalidActor;
            if (actor == 0UL) return false;
            failure = DurableGrantRevisionFailure.InvalidContainer;
            if (parentCapsule == null) return false;
            failure = DurableGrantRevisionFailure.UnsupportedRecord;
            if (!CampaignCharacterRecordCodec.TryDecodeOpaque(parentCapsule,
                    out CampaignCharacterRecordFrame frame, out _) || frame == null ||
                !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(frame.EncodingVersion) ||
                frame.GrantReceipts == null || frame.ArtifactProjections == null)
                return false;
            failure = DurableGrantRevisionFailure.InvalidActor;
            if (frame.SteamId != actor || frame.GrantReceipts.ActorSteamId != actor)
                return false;
            failure = DurableGrantRevisionFailure.ProjectionsPresent;
            if (frame.ArtifactProjections.Count != 0) return false;
            parent = frame;
            failure = DurableGrantRevisionFailure.None;
            return true;
        }

        private static bool TryFindReceipt(CharacterGrantDeliveryReceipts receipts,
            Guid originCampaignId, Guid eventId, out GrantDeliveryReceipt receipt)
        {
            for (int i = 0; i < receipts.Count; i++)
            {
                GrantDeliveryReceipt candidate = receipts.GetReceipt(i);
                if (candidate.OriginCampaignId == originCampaignId &&
                    candidate.EventId == eventId)
                {
                    receipt = candidate;
                    return true;
                }
            }
            receipt = null;
            return false;
        }

        private static string Key(Guid originCampaignId, Guid eventId)
            => originCampaignId.ToString("N") + ":" + eventId.ToString("N");
    }
}
