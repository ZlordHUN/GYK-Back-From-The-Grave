using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CampaignCharacterProfileStorageReadFailure
    {
        None,
        InvalidStream,
        InvalidLength,
        Truncated,
        GrewDuringRead,
        ReadFailed
    }

    /// <summary>
    /// Freezes one already-open local profile file handle into a bounded byte
    /// array. The caller must open the path once and pass that stream here so a
    /// pathname replacement cannot swap the bytes between metadata and read.
    /// </summary>
    internal static class CampaignCharacterProfileStorageReader
    {
        internal static bool TryRead(Stream stream, long maximumBytes,
            out byte[] content,
            out CampaignCharacterProfileStorageReadFailure failure)
        {
            content = null;
            failure = CampaignCharacterProfileStorageReadFailure.InvalidStream;
            if (stream == null || !stream.CanRead || !stream.CanSeek ||
                maximumBytes <= 0 || maximumBytes > int.MaxValue)
                return false;

            try
            {
                long start = stream.Position;
                long snapshotLength = stream.Length;
                long remaining = snapshotLength - start;
                if (start < 0 || remaining <= 0 || remaining > maximumBytes ||
                    remaining > int.MaxValue)
                {
                    failure = CampaignCharacterProfileStorageReadFailure.InvalidLength;
                    return false;
                }

                byte[] frozen = new byte[(int)remaining];
                int offset = 0;
                while (offset < frozen.Length)
                {
                    int read = stream.Read(frozen, offset, frozen.Length - offset);
                    if (read <= 0)
                    {
                        failure = CampaignCharacterProfileStorageReadFailure.Truncated;
                        return false;
                    }
                    offset += read;
                }

                int extra = stream.ReadByte();
                long finalLength = stream.Length;
                if (extra >= 0 || finalLength != snapshotLength)
                {
                    failure = CampaignCharacterProfileStorageReadFailure.GrewDuringRead;
                    return false;
                }

                content = frozen;
                failure = CampaignCharacterProfileStorageReadFailure.None;
                return true;
            }
            catch (Exception)
            {
                content = null;
                failure = CampaignCharacterProfileStorageReadFailure.ReadFailed;
                return false;
            }
        }
    }
}
