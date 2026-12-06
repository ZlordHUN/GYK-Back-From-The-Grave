using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Supplies the verified closed binary profile of the installed game's native
    /// save serializer. The production supplier is
    /// <c>NativeSaveIngressProfile.TryGetBinaryProfile</c>, which runs the
    /// serializer compatibility probes and so belongs on the main thread; the
    /// tests supply a hand-built profile.
    /// </summary>
    internal delegate bool LegacyNativeProfileProvider(
        out NativeSaveBinaryPreflight.Profile profile, out string error);

    /// <summary>
    /// The production <see cref="ILegacyDatSeedReader"/>: it reads the world seed
    /// of a native <c>.dat</c> and nothing else, and only after the complete frame
    /// has passed the closed native grammar.
    /// <para>
    /// The native file is the game's <c>GameSave.ToBinary</c> stream: an 80-byte
    /// opaque header, then a hash-keyed object graph and a string table
    /// (<c>SmartSerializer</c>). <c>dungeon_seed</c> is a root <c>int</c> member of
    /// <c>GameSave</c>. A scalar from a stream whose remaining bytes were never
    /// checked would be a guess, so the reader never skips ahead to the field: it
    /// hands the whole frame to <see cref="NativeSaveWorldSeedMetadata"/>, which
    /// walks every node with the closed profile (known members only, no duplicate
    /// members, bounded counts, depth and text, exact framing and end of data)
    /// before it returns the seed. It builds no <c>GameSave</c>, calls no
    /// serializer and never writes. Anything the profile does not expect, a
    /// negative seed, a frame outside the 32 MiB metadata bound, a profile that is
    /// not available, or any exception, is a refusal, which the classifier turns
    /// into a quarantine (<see cref="LegacySlotReason.DataSeedUnreadable"/>).
    /// </para>
    /// </summary>
    internal sealed class LegacyDatSeedReader : ILegacyDatSeedReader
    {
        private readonly LegacyNativeProfileProvider profiles;

        internal LegacyDatSeedReader(LegacyNativeProfileProvider profileProvider)
        {
            if (profileProvider == null) throw new ArgumentNullException(nameof(profileProvider));
            profiles = profileProvider;
        }

        public bool TryReadWorldSeed(byte[] ownedDatBytes, out int worldSeed)
        {
            worldSeed = -1;
            if (ownedDatBytes == null ||
                ownedDatBytes.Length < NativeSaveBinaryPreflight.HeaderBytes + sizeof(int) ||
                ownedDatBytes.Length > NativeSaveWorldSeedMetadata.MaxMetadataBytes)
                return false;
            try
            {
                if (!profiles(out NativeSaveBinaryPreflight.Profile profile, out _) ||
                    profile == null)
                    return false;
                if (!NativeSaveWorldSeedMetadata.TryRead(ownedDatBytes, profile,
                        out int seed, out _) || seed < 0)
                    return false;
                worldSeed = seed;
                return true;
            }
            catch (Exception)
            {
                worldSeed = -1;
                return false;
            }
        }
    }
}
