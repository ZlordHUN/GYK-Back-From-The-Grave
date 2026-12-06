using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Diagnostics only. A client whose received campaign checkpoint stops
    // counting as its current source refuses every host update that is checked
    // against the campaign head (inventories, the autopsy table's body). The
    // refusal said only "campaign source lifetime ended"; these describers name
    // the first pin that no longer holds, in the order the real checks
    // (IsExactReceivedTypedSourceForCustody and
    // IsPromotedNativeWorldLifetimeCurrentPassive) take them. They read the
    // same fields and change nothing.
    public static partial class SaveTransferManager
    {
        internal static string DescribeReceivedEntrySourceLifetime(
            object opaqueOwner, CheckpointManifest manifest,
            CampaignRevisionReference reference, GameSave exactDecodedSave,
            object exactDecodedMap, byte[] nativeDataDigest)
        {
            try
            {
                return opaqueOwner is ReceivedCheckpointEntryOwner owner
                    ? owner.DescribeExactReceivedTypedSource(manifest, reference,
                        exactDecodedSave, exactDecodedMap, nativeDataDigest)
                    : "the source is not a received checkpoint entry";
            }
            catch (Exception ex)
            {
                return "the description failed: " + ex.GetType().Name;
            }
        }

        private sealed partial class ReceivedCheckpointEntryOwner
        {
            internal string DescribeExactReceivedTypedSource(
                CheckpointManifest expectedManifest,
                CampaignRevisionReference expectedReference,
                GameSave expectedSave, object expectedMap,
                byte[] expectedNativeDataDigest)
            {
                if (expectedManifest == null || expectedReference == null ||
                    expectedSave == null || expectedMap == null ||
                    expectedNativeDataDigest == null)
                    return "an admitted pin is missing";
                if (nativeDataDigest == null || nativeDataLength <= 0)
                    return "the received native data is gone (entry phase " +
                        Volatile.Read(ref phase) + ")";
                if (nativeDataLength != (int)expectedManifest.NativeData.ByteLength)
                    return "the received native data length differs from the manifest";
                if (entrySnapshot == null)
                    return "the entry snapshot is gone (entry phase " + Volatile.Read(ref phase) + ")";
                if (!ReferenceEquals(entrySnapshot.Manifest, expectedManifest))
                    return "the entry snapshot's manifest changed";
                if (!ReferenceEquals(entrySnapshot.Reference, expectedReference))
                    return "the entry snapshot's revision reference changed";
                if (!ReferenceEquals(nativeDecodedSave, expectedSave))
                    return "the entry's decoded save changed";
                if (!ReferenceEquals(nativeDecodedMap, expectedMap))
                    return "the entry's decoded map changed";
                if (!ReferenceEquals(expectedSave.map, expectedMap))
                    return "the save's map object was replaced";
                if (!TypedCheckpointReader.BytesEqual(nativeDataDigest, expectedNativeDataDigest))
                    return "the received native data digest differs";
                NativeWorldSnapshotRetention retention = promotedSnapshotRetention;
                if (retention == null)
                    return IsPassiveTransferPreparationCurrent()
                        ? null
                        : "the world was not promoted and the transfer preparation ended (entry phase " +
                          Volatile.Read(ref phase) + ")";
                if (retention.IsRetired)
                    return "the promoted world snapshot was retired (entry phase " +
                        Volatile.Read(ref phase) + ")";
                if (!retention.IsExact(this, retention.MaterializationIdentity, entrySnapshot))
                    return "the promoted snapshot is not this entry's exact snapshot";
                if (!entrySnapshot.IsOpen)
                    return "the entry snapshot was closed";
                if (Volatile.Read(ref phase) != ReceivedEntryPhaseWorldPromoted)
                    return "the entry phase is " + Volatile.Read(ref phase) + ", not world-promoted";
                return DescribePromotedNativeWorldLifetime(retention);
            }

            private string DescribePromotedNativeWorldLifetime(
                NativeWorldSnapshotRetention exactHandle)
            {
                ReceivedTypedEntryMaterialization m = exactHandle?.MaterializationIdentity;
                WorldGenerationNativeRoots roots = nativeActivatedRoots;
                TypedCheckpointCustody custody = m?.Preparation?.Custody;
                if (!ReferenceEquals(nativeMaterialization, m))
                    return "the native materialization was replaced";
                if (!ReferenceEquals(activeReceivedNativeEntry, this))
                    return activeReceivedNativeEntry == null
                        ? "no received entry is active any more"
                        : "another received entry is active";
                if (nativeEntryState != 4)
                    return "the native entry state is " + nativeEntryState + ", not 4";
                if (roots == null) return "no activated world roots";
                string rootsStale = roots.DescribeStaleness();
                if (rootsStale != null) return rootsStale;
                if (custody == null || typedAdmission == null ||
                    !ReferenceEquals(typedAdmission.Custody, custody))
                    return "the typed admission's custody changed";
                if (!ReferenceEquals(entrySnapshot?.Manifest, m.Preparation.Manifest) ||
                    !ReferenceEquals(entrySnapshot?.Reference, m.Preparation.Reference))
                    return "the entry snapshot no longer matches the materialization";
                byte[] custodyDigest = custody.GetNativeDataDigest();
                byte[] materializationDigest = m.GetNativeDataDigest();
                if (custodyDigest == null || materializationDigest == null ||
                    nativeDataLength != m.Preparation.NativeDataByteLength ||
                    !TypedCheckpointReader.BytesEqual(nativeDataDigest, custodyDigest) ||
                    !TypedCheckpointReader.BytesEqual(nativeDataDigest, materializationDigest))
                    return "the native data digests disagree";
                if (!ReferenceEquals(custody.DecodedSave, m.DecodedSave) ||
                    !ReferenceEquals(custody.DecodedMap, m.DecodedMap))
                    return "the custody's decoded save or map changed";
                if (!ReferenceEquals(MainGame.me, nativeGame))
                    return "the game object was replaced";
                if (!ReferenceEquals(nativeGame?.save, m.DecodedSave))
                    return "the game's save object was replaced";
                if (!ReferenceEquals(nativeGame?.save_slot, nativeSlot))
                    return "the game's save slot was replaced (now '" +
                        nativeGame?.save_slot?.filename_no_extension + "')";
                if (!ReferenceEquals(nativeSlot?.linked_save, m.DecodedSave))
                    return "the save slot's linked save was replaced";
                if (!string.Equals(nativeSlot?.filename_no_extension, m.MaterializedBasename,
                        StringComparison.Ordinal))
                    return "the save slot was renamed (now '" + nativeSlot?.filename_no_extension + "')";
                if (!ReferenceEquals(transport, SteamP2PManager.Instance))
                    return "the transport was replaced";
                if (!ReferenceEquals(transport?.WorldEntryAdmissionSession, session))
                    return "the world-entry session was replaced";
                if (attempt == null || session == null || !attempt.MatchesSession(session))
                    return "the join attempt no longer matches the session";
                if (m.ActorSteamId != session.LocalActorSteamId ||
                    m.ActorSteamId != request?.Actor.m_SteamID)
                    return "the local actor changed";
                if (!transport.IsActiveWorldGenerationCurrent(session, attempt.WorldGenerationId, roots))
                    return "the active world generation moved on from the joined one (" +
                        attempt.WorldGenerationId + " -> " + transport.ActiveWorldGenerationId + ")";
                if (m.MaterializationReceipt == null || m.Reference == null ||
                    !m.MaterializationReceipt.SourceReference.Equals(m.Reference))
                    return "the materialization receipt no longer names the joined revision";
                if (!IsNativeMaterializationDlcCurrent(m, checkAvailability: false))
                    return "the DLC set of the joined world changed";
                return null;
            }
        }
    }
}
