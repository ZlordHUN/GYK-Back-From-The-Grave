using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class NativeRootDigestProduction
    {
        /// <summary>
        /// The bounded reader over the exact native bytes, under the native binary profile. It reads
        /// bytes only and creates no game object. Compiled only by the game project.
        /// </summary>
        internal static bool ReadRootMemberDigests(byte[] nativeData,
            out IReadOnlyList<KeyValuePair<string, byte[]>> members, out string refusal)
        {
            members = null;
            refusal = "the native binary profile is unavailable";
            if (nativeData == null) return false;
            if (!NativeSaveIngressProfile.TryGetBinaryProfile(out NativeSaveBinaryPreflight.Profile profile,
                    out string profileError))
            {
                refusal = string.IsNullOrEmpty(profileError) ? refusal : profileError;
                return false;
            }
            return NativeSaveBinaryPreflight.TryReadRootMemberDigests(nativeData, profile,
                out members, out refusal);
        }
    }
}
