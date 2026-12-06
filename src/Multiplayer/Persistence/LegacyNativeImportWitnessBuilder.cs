using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Ownership evidence produced by the game-bound adapter only after
    /// LegacySaveOwnershipMapper has mapped the exact decoded GameSave against
    /// the scanner's physical root names. The values are copied from that map;
    /// the root-name list by itself cannot prove a zero residual.
    /// </summary>
    internal sealed class LegacyNativeImportOwnershipProof
    {
        private readonly string[] physicalRootNames;
        private readonly Func<bool> isCurrent;
        private int invalidated;

        internal LegacyNativeImportOwnershipProof(bool mapperProved,
            LegacyNativeImportFieldOwnership ownership,
            IReadOnlyList<string> exactPhysicalRootNames,
            Func<bool> currentness)
        {
            IsProven = mapperProved && ownership != null &&
                ownership.ResidualFields == 0 && ownership.CampaignFields > 0 &&
                ownership.PersonalFields > 0 && exactPhysicalRootNames != null &&
                currentness != null;
            FieldOwnership = ownership;
            physicalRootNames = exactPhysicalRootNames == null
                ? Array.Empty<string>() : CopyNames(exactPhysicalRootNames);
            isCurrent = currentness;
        }

        internal bool IsProven { get; }

        internal LegacyNativeImportFieldOwnership FieldOwnership { get; }

        internal bool IsStillCurrent()
        {
            if (!IsProven || isCurrent == null || Interlocked.CompareExchange(ref invalidated, 0, 0) != 0)
                return false;
            bool current;
            try { current = isCurrent(); }
            catch (Exception) { current = false; }
            if (!current) Interlocked.Exchange(ref invalidated, 1);
            return current;
        }

        internal bool MatchesPhysicalRootMembers(
            IReadOnlyList<LegacyNativeImportRootMember> members)
        {
            if (!IsProven || members == null || members.Count != physicalRootNames.Length)
                return false;
            for (int index = 0; index < physicalRootNames.Length; index++)
                if (members[index] == null ||
                    !string.Equals(physicalRootNames[index], members[index].Name,
                        StringComparison.Ordinal))
                    return false;
            return true;
        }

        private static string[] CopyNames(IReadOnlyList<string> names)
        {
            var copy = new string[names.Count];
            for (int index = 0; index < copy.Length; index++)
                copy[index] = names[index];
            return copy;
        }
    }

    /// <summary>
    /// One named native save root member: its physical field name and SHA-256
    /// digest as reported by NativeSaveBinaryPreflight after a complete profile
    /// walk. The name is cross-checked with the ownership map; it is not itself
    /// proof of the mixed-stat split.
    /// </summary>
    internal sealed class LegacyNativeImportRootMember
    {
        private readonly byte[] digest;

        internal LegacyNativeImportRootMember(string name, byte[] memberDigest)
        {
            Name = name;
            digest = memberDigest == null ? null : (byte[])memberDigest.Clone();
        }

        internal string Name { get; }

        internal byte[] GetDigest() => digest == null ? null : (byte[])digest.Clone();
    }

    /// <summary>
    /// Builds a GKNW v2 witness from the exact .dat bytes, verified serializer
    /// header version, physical root members, and a proof copied from the
    /// mapper's exact decoded object. The GKOM digest and mapper counts are
    /// carried into the witness. This builder has no game-object or file access.
    /// </summary>
    internal static class LegacyNativeImportWitnessBuilder
    {
        internal const int MaximumRootMembers = 64;
        private const int NativeSerializerHeaderVersion = 1;

        internal static bool TryBuild(LegacyConversionClaim claim, byte[] exactDatBytes,
            ulong localOwner, int worldSeed, ushort serializerHeaderVersion,
            IReadOnlyList<LegacyNativeImportRootMember> members,
            LegacyNativeImportOwnershipProof ownershipProof,
            Func<bool> isCurrent, ulong loadGeneration,
            out LegacyNativeImportWitness witness,
            out LegacyNativeImportWitnessFailure failure, out string refusal) =>
            TryBuild(claim, exactDatBytes, localOwner, worldSeed, serializerHeaderVersion,
                members, ownershipProof, isCurrent, loadGeneration,
                LegacyNativeImportOwnershipTable.Entries,
                out witness, out failure, out refusal);

        internal static bool TryBuild(LegacyConversionClaim claim, byte[] exactDatBytes,
            ulong localOwner, int worldSeed, ushort serializerHeaderVersion,
            IReadOnlyList<LegacyNativeImportRootMember> members,
            LegacyNativeImportOwnershipProof ownershipProof,
            Func<bool> isCurrent, ulong loadGeneration,
            IReadOnlyList<LegacyNativeImportOwnershipTable.Entry> table,
            out LegacyNativeImportWitness witness, out LegacyNativeImportWitnessFailure failure,
            out string refusal)
        {
            witness = null;
            failure = LegacyNativeImportWitnessFailure.InvalidInput;
            refusal = "the native-import witness inputs are incomplete";
            if (claim == null || exactDatBytes == null || members == null || isCurrent == null)
                return false;
            if (ownershipProof == null)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidFieldOwnership;
                refusal = "physical root names cannot prove the decoded save's field ownership";
                return false;
            }
            if (serializerHeaderVersion != NativeSerializerHeaderVersion)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidFormat;
                refusal = "the verified native serializer header version is unsupported";
                return false;
            }
            if (!ownershipProof.IsProven ||
                !ownershipProof.MatchesPhysicalRootMembers(members) ||
                !ownershipProof.IsStillCurrent())
            {
                failure = LegacyNativeImportWitnessFailure.InvalidFieldOwnership;
                refusal = "the exact decoded save has no current zero-residual ownership proof";
                return false;
            }
            if (!LegacyNativeImportOwnershipTable.IsWellFormed(table))
            {
                failure = LegacyNativeImportWitnessFailure.InvalidFieldOwnership;
                refusal = "the native root ownership table is malformed";
                return false;
            }
            if (members.Count < 1 || members.Count > MaximumRootMembers)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidRoots;
                refusal = "the native root member count is outside the supported bound";
                return false;
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            var digests = new List<byte[]>(members.Count);
            for (int index = 0; index < members.Count; index++)
            {
                LegacyNativeImportRootMember member = members[index];
                if (member == null || string.IsNullOrEmpty(member.Name))
                {
                    failure = LegacyNativeImportWitnessFailure.InvalidRoots;
                    refusal = "a physical native root member has no name";
                    return false;
                }
                byte[] memberDigest = member.GetDigest();
                if (memberDigest == null || memberDigest.Length != LegacyNativeImportWitnessCodec.DigestBytes)
                {
                    failure = LegacyNativeImportWitnessFailure.InvalidRoots;
                    refusal = "a native root member digest is not 32 bytes";
                    return false;
                }
                if (!names.Add(member.Name))
                {
                    failure = LegacyNativeImportWitnessFailure.InvalidRoots;
                    refusal = "a native root member name appears more than once";
                    return false;
                }
                if (!LegacyNativeImportOwnershipTable.TryClassify(table, member.Name, out _))
                {
                    failure = LegacyNativeImportWitnessFailure.ResidualFieldsPresent;
                    refusal = "a physical native root member is absent from the ownership table";
                    return false;
                }
                digests.Add(memberDigest);
            }
            if (!ownershipProof.IsStillCurrent() || !isCurrent())
            {
                failure = LegacyNativeImportWitnessFailure.LifetimeUnavailable;
                refusal = "the native-import load changed while its proof was checked";
                return false;
            }
            if (!LegacyNativeImportRoots.TryCreate(serializerHeaderVersion, digests,
                    out LegacyNativeImportRoots roots, out LegacyNativeImportWitnessFailure rootFailure))
            {
                failure = rootFailure == LegacyNativeImportWitnessFailure.None
                    ? LegacyNativeImportWitnessFailure.InvalidRoots : rootFailure;
                refusal = "the native root digests do not form a canonical root set";
                return false;
            }
            LegacyNativeImportFieldOwnership ownership = ownershipProof.FieldOwnership;
            if (ownership == null || ownership.ResidualFields != 0 ||
                ownership.CampaignFields < 1 || ownership.PersonalFields < 1 ||
                ownership.GetDigest() == null || ownership.GetDigest().Length != LegacyNativeImportWitnessCodec.DigestBytes)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidFieldOwnership;
                refusal = "the mapper ownership summary is incomplete";
                return false;
            }
            int currentnessEnded = 0;
            Func<bool> mapAndLoadCurrent = () =>
            {
                if (Interlocked.CompareExchange(ref currentnessEnded, 0, 0) != 0)
                    return false;
                bool selectionCurrent;
                try { selectionCurrent = isCurrent(); }
                catch (Exception) { selectionCurrent = false; }
                // Always call the proof after the outer predicate, even when it
                // is already false. Its mapper load-window latch must observe the
                // end so the same witness cannot revive if the claim is selected
                // again later.
                bool ownershipCurrent = ownershipProof.IsStillCurrent();
                if (!selectionCurrent || !ownershipCurrent)
                {
                    Interlocked.Exchange(ref currentnessEnded, 1);
                    return false;
                }
                return true;
            };
            return LegacyNativeImportWitness.TryCreate(claim, exactDatBytes, localOwner, worldSeed,
                serializerHeaderVersion, roots, ownership, loadGeneration, mapAndLoadCurrent,
                out witness, out failure, out refusal);
        }
    }
}
