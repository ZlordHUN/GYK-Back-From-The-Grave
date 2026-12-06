using System;
using System.IO;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Copies one exact manifest-declared component and checks the digest of the
    /// bytes submitted to the destination. Both streams remain caller-owned;
    /// neither is sought, flushed or closed. A failed copy can leave a prefix
    /// in the destination. Success is not proof of persisted destination bytes,
    /// durability or publication, and exposes no checkpoint reference.
    /// </summary>
    public static class CheckpointComponentCopy
    {
        // Each read and write through a fenced stream pays its fence twice,
        // before and after the operation. A 1 MiB buffer keeps every fence at
        // the same points and cuts the number of those operations about
        // sixteen times for large components. The buffer is owned by one
        // copy and never shared or retained.
        private const int BufferBytes = 1024 * 1024;

        public static bool TryCopy(Stream source, Stream destination,
            CheckpointBlobReference blob, out CheckpointManifestFailure failure)
        {
            failure = CheckpointManifestFailure.MissingComponent;
            if (source == null || destination == null || blob == null)
                return false;

            failure = CheckpointManifestFailure.ContentReadFailed;
            try
            {
                if (!source.CanRead)
                    return false;
                try
                {
                    if (!destination.CanWrite)
                    {
                        failure = CheckpointManifestFailure.ContentWriteFailed;
                        return false;
                    }
                }
                catch (Exception)
                {
                    failure = CheckpointManifestFailure.ContentWriteFailed;
                    return false;
                }

                var buffer = new byte[BufferBytes];
                using (SHA256 hash = SHA256.Create())
                {
                    ulong remaining = blob.ByteLength;
                    while (remaining != 0)
                    {
                        int requested = remaining < (ulong)buffer.Length
                            ? (int)remaining : buffer.Length;
                        int read = source.Read(buffer, 0, requested);
                        if (read < 0 || read > requested)
                            return false;
                        if (read == 0)
                        {
                            failure = CheckpointManifestFailure.ContentLengthMismatch;
                            return false;
                        }

                        // Hash the exact bytes supplied to Write, before a
                        // custom destination can change the caller's buffer.
                        hash.TransformBlock(buffer, 0, read, buffer, 0);
                        try
                        {
                            destination.Write(buffer, 0, read);
                        }
                        catch (Exception)
                        {
                            failure = CheckpointManifestFailure.ContentWriteFailed;
                            return false;
                        }
                        remaining -= (ulong)read;
                    }

                    // Stream lengths and positions are not evidence of EOF.
                    // Never copy a byte beyond the declared component length.
                    int extra = source.Read(buffer, 0, 1);
                    if (extra < 0 || extra > 1)
                        return false;
                    if (extra != 0)
                    {
                        failure = CheckpointManifestFailure.ContentLengthMismatch;
                        return false;
                    }

                    hash.TransformFinalBlock(new byte[0], 0, 0);
                    byte[] actual = hash.Hash;
                    byte[] expected = blob.GetHash();
                    if (actual == null || actual.Length != expected.Length)
                        return false;
                    int difference = 0;
                    for (int i = 0; i < actual.Length; i++)
                        difference |= actual[i] ^ expected[i];
                    if (difference != 0)
                    {
                        failure = CheckpointManifestFailure.ContentHashMismatch;
                        return false;
                    }
                }
            }
            catch (Exception)
            {
                failure = CheckpointManifestFailure.ContentReadFailed;
                return false;
            }
            failure = CheckpointManifestFailure.None;
            return true;
        }
    }
}
