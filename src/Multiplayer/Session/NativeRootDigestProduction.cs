using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The root-member digest set of one exact native frame (WP-11 S2). The portable part
    /// holds the set construction; ReadRootMemberDigests is defined by the game-bound part
    /// (the bounded reader behind the native binary profile) and by the test seam, so the
    /// H1 suites compile this file without the game's profile.
    /// </summary>
    internal static partial class NativeRootDigestProduction
    {
        /// <summary>The canonical root-member digest set of one exact native frame.</summary>
        internal static bool TryReadRootDigestSet(byte[] nativeData,
            out CheckpointRootDigestSet set, out string refusal)
        {
            set = null;
            if (!ReadRootMemberDigests(nativeData,
                    out IReadOnlyList<KeyValuePair<string, byte[]>> members, out refusal))
                return false;
            return CheckpointRootDigestSet.TryCreate(members, out set, out refusal);
        }
    }
}
