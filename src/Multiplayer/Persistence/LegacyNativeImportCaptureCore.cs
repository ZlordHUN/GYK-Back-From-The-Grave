using System;
using System.Collections.Generic;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The game-bound stages of one native-import capture. The adapter begins a
    /// permit for the exact bytes, reads a verified profile frame, decodes those
    /// bytes, maps that exact decoded object, and returns its ownership proof.
    /// </summary>
    internal interface ILegacyNativeImportCaptureStages
    {
        bool TryBegin(byte[] exactDatBytes, Func<bool> isCurrent, out object session, out string refusal);

        bool TryReadRootMembers(object session, byte[] exactDatBytes,
            out IReadOnlyList<KeyValuePair<string, byte[]>> members, out string refusal);

        /// <summary>The signed serializer header version from that complete, verified native frame.</summary>
        bool TryReadFormat(object session, byte[] exactDatBytes, out ushort formatVersion, out string refusal);

        /// <summary>
        /// Decodes the same bytes and returns proof from the exact decoded object.
        /// The proof must match the physical root names and remain current after
        /// the decode permit has been released.
        /// </summary>
        bool TryDecodeAndValidate(object session, byte[] exactDatBytes,
            LegacyConversionClaim claim,
            IReadOnlyList<KeyValuePair<string, byte[]>> physicalRootMembers,
            Func<bool> isCurrent,
            out LegacyNativeImportOwnershipProof ownershipProof, out string refusal);

        void End(object session);
    }

    /// <summary>
    /// Portable orchestration around the game-bound native capture adapter. It
    /// validates claim bytes, owner, seed and roster before reserving the decode
    /// permit, then checks the mapper proof and load lifetime both before and
    /// after releasing the permit. It never loads or mutates game state.
    /// </summary>
    internal sealed class LegacyNativeImportCaptureCore : ILegacyNativeImportWitnessSource
    {
        private static long attempts;
        private readonly ILegacyNativeImportCaptureStages stages;
        private readonly IReadOnlyList<LegacyNativeImportOwnershipTable.Entry> table;

        internal LegacyNativeImportCaptureCore(ILegacyNativeImportCaptureStages captureStages,
            IReadOnlyList<LegacyNativeImportOwnershipTable.Entry> ownershipTable = null)
        {
            stages = captureStages ?? throw new ArgumentNullException(nameof(captureStages));
            table = ownershipTable ?? LegacyNativeImportOwnershipTable.Entries;
        }

        public bool TryCapture(LegacyConversionClaim claim, byte[] loadedDatSha256, byte[] exactDatBytes,
            ulong localOwner, int worldSeed, Func<bool> isCurrent,
            out LegacyNativeImportWitness witness, out LegacyNativeImportWitnessFailure failure)
        {
            witness = null;
            failure = LegacyNativeImportWitnessFailure.InvalidInput;
            if (claim == null || exactDatBytes == null || loadedDatSha256 == null || isCurrent == null ||
                localOwner == 0UL || localOwner != claim.HostSteamId || worldSeed < 0 ||
                worldSeed != claim.WorldSeed || claim.CampaignId == Guid.Empty || claim.Roster == null ||
                !claim.Roster.Contains(localOwner))
                return false;
            byte[] ownedBytes;
            byte[] ownedLoadedDigest;
            try
            {
                ownedBytes = (byte[])exactDatBytes.Clone();
                ownedLoadedDigest = (byte[])loadedDatSha256.Clone();
            }
            catch (Exception)
            {
                failure = LegacyNativeImportWitnessFailure.Malformed;
                return false;
            }
            byte[] actualDigest = LegacyNativeImportWitness.Hash(ownedBytes);
            if (!LegacyNativeImportWitness.BytesEqual(actualDigest, ownedLoadedDigest) ||
                !LegacyNativeImportWitness.BytesEqual(actualDigest, claim.GetDatSha256()))
            {
                failure = LegacyNativeImportWitnessFailure.InvalidDigest;
                return false;
            }

            LegacyNativeImportWitness candidate = null;
            LegacyNativeImportOwnershipProof proof = null;
            object session = null;
            bool valid = false;
            try
            {
                if (!isCurrent())
                {
                    failure = LegacyNativeImportWitnessFailure.LifetimeUnavailable;
                }
                else if (!stages.TryBegin(ownedBytes, isCurrent, out session, out _) || session == null)
                {
                    failure = LegacyNativeImportWitnessFailure.Malformed;
                }
                else if (!stages.TryReadRootMembers(session, ownedBytes,
                    out IReadOnlyList<KeyValuePair<string, byte[]>> scannedMembers, out _) ||
                    scannedMembers == null)
                {
                    failure = LegacyNativeImportWitnessFailure.InvalidRoots;
                }
                else
                {
                    // Freeze observer output before any native decoder or
                    // currentness callback can run.
                    var physicalMembers = new List<KeyValuePair<string, byte[]>>(scannedMembers.Count);
                    foreach (KeyValuePair<string, byte[]> member in scannedMembers)
                        physicalMembers.Add(new KeyValuePair<string, byte[]>(member.Key,
                            member.Value == null ? null : (byte[])member.Value.Clone()));
                    if (!stages.TryReadFormat(session, ownedBytes, out ushort formatVersion, out _))
                    {
                        failure = LegacyNativeImportWitnessFailure.InvalidFormat;
                    }
                    else if (!stages.TryDecodeAndValidate(session, ownedBytes, claim,
                        physicalMembers, isCurrent, out proof, out _) || proof == null)
                    {
                        failure = LegacyNativeImportWitnessFailure.InvalidFieldOwnership;
                    }
                    else if (!isCurrent() || !proof.IsStillCurrent())
                    {
                        failure = LegacyNativeImportWitnessFailure.LifetimeUnavailable;
                    }
                    else
                    {
                        var named = new List<LegacyNativeImportRootMember>(physicalMembers.Count);
                        foreach (KeyValuePair<string, byte[]> member in physicalMembers)
                            named.Add(new LegacyNativeImportRootMember(member.Key, member.Value));
                        ulong generation = (ulong)Interlocked.Increment(ref attempts);
                        valid = LegacyNativeImportWitnessBuilder.TryBuild(claim, ownedBytes,
                            localOwner, worldSeed, formatVersion, named, proof, isCurrent,
                            generation, table, out candidate, out failure, out _);
                    }
                }
            }
            catch (Exception)
            {
                candidate = null;
                valid = false;
                failure = LegacyNativeImportWitnessFailure.Malformed;
            }
            finally
            {
                if (session != null)
                {
                    try { stages.End(session); }
                    catch (Exception) { }
                }
            }

            // The map's own currentness includes source snapshots and its load
            // window. Check it after End so a permit-backed predicate cannot be
            // mistaken for a lasting proof.
            if (!valid || candidate == null) return false;
            bool remainsCurrent;
            try
            {
                remainsCurrent = isCurrent() && proof != null && proof.IsStillCurrent() &&
                    candidate.IsCurrent();
            }
            catch (Exception) { remainsCurrent = false; }
            if (!remainsCurrent)
            {
                failure = LegacyNativeImportWitnessFailure.LifetimeUnavailable;
                return false;
            }
            witness = candidate;
            failure = LegacyNativeImportWitnessFailure.None;
            return true;
        }
    }
}
