using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// What the game holds loaded, through the native-import route (the ordinary host load of a
    /// save that is not a typed campaign), at the moment the live step asks. Main thread only.
    /// </summary>
    internal interface ILegacyConversionLiveWorld
    {
        /// <summary>
        /// Describes the loaded world: the SHA-256 of the exact <c>.dat</c> bytes it was decoded
        /// from and the host character's position. False with <see cref="LegacyConversionLiveRefusal.NotNow"/>
        /// when no such world is loaded yet (or the player left); false with
        /// <see cref="LegacyConversionLiveRefusal.SaveRefused"/> when the game's own admission refused
        /// these exact bytes on load. It never loads anything on its own authority.
        /// </summary>
        bool TryDescribe(LegacyConversionClaim claim, Func<bool> isCurrent, out byte[] loadedDatSha256,
            out float x, out float y, out float z, out LegacyConversionLiveRefusal refusal);
    }

    /// <summary>
    /// A loaded world that may not be able to say where the host stands (A38/L4): the capture then carries no
    /// position and the coordinator seeds it from the legacy position file's host entry, or defers.
    /// </summary>
    internal interface ILegacyConversionLiveWorldWithOptionalPosition : ILegacyConversionLiveWorld
    {
        bool TryDescribe(LegacyConversionClaim claim, Func<bool> isCurrent, out byte[] loadedDatSha256,
            out float x, out float y, out float z, out bool hasPosition, out LegacyConversionLiveRefusal refusal);
    }

    /// <summary>
    /// The same description as <see cref="ILegacyConversionLiveWorld"/>, but the port hands over the
    /// exact <c>.dat</c> bytes the loaded world was decoded from, not only their digest. The live source
    /// derives the digest from those bytes, so a witness source can check the bytes it is given. In-process
    /// only: nothing here is written to a file or sent on the wire.
    /// </summary>
    internal interface ILegacyConversionLiveWorldExactBytes : ILegacyConversionLiveWorld
    {
        bool TryDescribeExact(LegacyConversionClaim claim, Func<bool> isCurrent, out byte[] exactDatBytes,
            out float x, out float y, out float z, out bool hasPosition, out LegacyConversionLiveRefusal refusal);
    }

    /// <summary>
    /// Produces the host's record at character revision one from the live character of the loaded
    /// world: the host-character producer of the typed host checkpoint, asked for revision one
    /// with zero mixed-stat residuals, no grant receipts and no artifact projections. Main thread
    /// only. It never writes a file and never changes the live character.
    /// </summary>
    internal interface ILegacyConversionHostRecordProducer
    {
        bool TryProduceRevisionOne(ulong expectedHost, Func<bool> isCurrent, out ulong capturedHost,
            out byte[] encodedCapsule, out string refusal);
    }

    /// <summary>
    /// The live step of a legacy conversion (<see cref="ILegacyConversionLive"/>), composed of the
    /// game-bound ports above. It checks nothing the coordinator checks again (the host, the loaded
    /// digest and the record's admission are the coordinator's); its work is to deliver the capture,
    /// or to say honestly that it cannot now (NotNow, so the conversion defers and the next selection
    /// resumes) or that the game refused the save (SaveRefused, so it quarantines). Any fault is NotNow.
    /// With a witness source, a world that cannot give its exact bytes, or a witness that does not
    /// match the claim, refuses with NativeWitnessRefused.
    /// </summary>
    internal sealed class LegacyConversionLiveSource : ILegacyConversionLive
    {
        private readonly ILegacyConversionLiveWorld world;
        private readonly ILegacyConversionHostRecordProducer producer;
        private readonly ILegacyNativeImportWitnessSource witnessSource;

        internal LegacyConversionLiveSource(ILegacyConversionLiveWorld liveWorld,
            ILegacyConversionHostRecordProducer hostRecordProducer)
            : this(liveWorld, hostRecordProducer, null) { }

        internal LegacyConversionLiveSource(ILegacyConversionLiveWorld liveWorld,
            ILegacyConversionHostRecordProducer hostRecordProducer,
            ILegacyNativeImportWitnessSource nativeWitnessSource)
        {
            world = liveWorld ?? throw new ArgumentNullException(nameof(liveWorld));
            producer = hostRecordProducer ?? throw new ArgumentNullException(nameof(hostRecordProducer));
            witnessSource = nativeWitnessSource;
        }

        public bool TryLoadAndCaptureHost(LegacyConversionClaim claim, Func<bool> isCurrent,
            out LegacyConversionLiveCapture capture, out LegacyConversionLiveRefusal refusal)
        {
            capture = null;
            refusal = LegacyConversionLiveRefusal.NotNow;
            if (claim == null || isCurrent == null) return false;
            try
            {
                if (!isCurrent()) return false;
                byte[] digest = null;
                byte[] exactDatBytes = null;
                float x, y, z;
                bool hasPosition = true;
                LegacyConversionLiveRefusal worldRefusal;
                bool described;
                if (world is ILegacyConversionLiveWorldExactBytes exact)
                {
                    described = exact.TryDescribeExact(claim, isCurrent, out exactDatBytes, out x, out y, out z,
                        out hasPosition, out worldRefusal);
                    if (described) digest = LegacyNativeImportWitness.Hash(exactDatBytes);
                }
                else if (world is ILegacyConversionLiveWorldWithOptionalPosition optional)
                {
                    described = optional.TryDescribe(claim, isCurrent, out digest, out x, out y, out z,
                        out hasPosition, out worldRefusal);
                }
                else
                {
                    described = world.TryDescribe(claim, isCurrent, out digest, out x, out y, out z,
                        out worldRefusal);
                }
                if (!described)
                {
                    refusal = worldRefusal == LegacyConversionLiveRefusal.SaveRefused
                        ? LegacyConversionLiveRefusal.SaveRefused : LegacyConversionLiveRefusal.NotNow;
                    return false;
                }
                if (!isCurrent() ||
                    !producer.TryProduceRevisionOne(claim.HostSteamId, isCurrent, out ulong capturedHost,
                        out byte[] capsule, out _) || capsule == null || !isCurrent())
                    return false;
                LegacyNativeImportWitness witness = null;
                if (witnessSource != null)
                {
                    if (exactDatBytes == null || !isCurrent() ||
                        !witnessSource.TryCapture(claim, digest, exactDatBytes, claim.HostSteamId,
                            claim.WorldSeed, isCurrent, out witness, out _) ||
                        witness == null || !witness.IsRequiredCurrentEvidence ||
                        !witness.MatchesClaim(claim) || !witness.IsCurrent())
                    {
                        capture = null;
                        refusal = LegacyConversionLiveRefusal.NativeWitnessRefused;
                        return false;
                    }
                }
                capture = new LegacyConversionLiveCapture(capturedHost, digest, capsule, x, y, z,
                    hasPosition, witness);
                refusal = LegacyConversionLiveRefusal.None;
                return true;
            }
            catch (Exception)
            {
                capture = null;
                refusal = LegacyConversionLiveRefusal.NotNow;
                return false;
            }
        }
    }
}
