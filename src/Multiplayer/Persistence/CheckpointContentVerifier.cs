using System;
using System.IO;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Verifies the exact bytes of every manifest-referenced component using
    /// bounded streaming reads. Each returned stream transfers ownership to this
    /// verifier and is disposed before a checkpoint reference can be returned.
    /// This proves neither component schemas nor authority, preparation,
    /// durability or an immutable source. A future publisher must verify staged
    /// immutable blobs and retain that exact content through publication.
    /// </summary>
    public static class CheckpointContentVerifier
    {
        private const int BufferBytes = 64 * 1024;

        public static bool TryVerify(
            CheckpointManifest manifest,
            Func<CheckpointComponentReference, Stream> openComponent,
            out CampaignRevisionReference reference,
            out CheckpointManifestFailure failure)
        {
            reference = null;
            if (manifest == null)
            {
                failure = CheckpointManifestFailure.MissingManifest;
                return false;
            }
            if (openComponent == null)
            {
                failure = CheckpointManifestFailure.MissingComponent;
                return false;
            }

            try
            {
                var buffer = new byte[BufferBytes];
                for (int i = 0; i < manifest.ComponentCount; i++)
                {
                    if (!TryVerifyComponent(manifest.GetComponent(i),
                            openComponent, buffer, out failure))
                        return false;
                }

                // No reference is exposed until all sources, including their
                // disposal boundaries, have completed successfully. Only the
                // complete canonical manifest identifies this checkpoint.
                if (!CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference verified, out failure))
                    return false;
                reference = verified;
                return true;
            }
            catch (Exception)
            {
                reference = null;
                failure = CheckpointManifestFailure.ContentReadFailed;
                return false;
            }
        }

        private static bool TryVerifyComponent(
            CheckpointComponentReference component,
            Func<CheckpointComponentReference, Stream> openComponent,
            byte[] buffer,
            out CheckpointManifestFailure failure)
        {
            Stream stream = null;
            bool verified = false;
            failure = CheckpointManifestFailure.ContentReadFailed;
            try
            {
                stream = openComponent(component);
                if (stream == null)
                {
                    failure = CheckpointManifestFailure.MissingComponent;
                }
                else if (stream.CanRead)
                {
                    verified = TryVerifyBytes(stream, component.Blob,
                        buffer, out failure);
                }
            }
            catch (Exception)
            {
                failure = CheckpointManifestFailure.ContentReadFailed;
            }
            finally
            {
                if (stream != null)
                {
                    try
                    {
                        stream.Dispose();
                    }
                    catch (Exception)
                    {
                        verified = false;
                        failure = CheckpointManifestFailure.ContentReadFailed;
                    }
                }
            }
            return verified;
        }

        private static bool TryVerifyBytes(
            Stream stream,
            CheckpointBlobReference blob,
            byte[] buffer,
            out CheckpointManifestFailure failure)
        {
            failure = CheckpointManifestFailure.ContentReadFailed;
            using (SHA256 hash = SHA256.Create())
            {
                ulong remaining = blob.ByteLength;
                while (remaining != 0)
                {
                    int requested = remaining < (ulong)buffer.Length
                        ? (int)remaining : buffer.Length;
                    int read = stream.Read(buffer, 0, requested);
                    // A custom stream must still obey Stream.Read's contract.
                    if (read < 0 || read > requested)
                        return false;
                    if (read == 0)
                    {
                        failure = CheckpointManifestFailure.ContentLengthMismatch;
                        return false;
                    }
                    hash.TransformBlock(buffer, 0, read, buffer, 0);
                    remaining -= (ulong)read;
                }

                // Do not trust Length, Position, CanSeek or a matching prefix.
                // Even a non-seekable source must end at the declared boundary.
                int extra = stream.Read(buffer, 0, 1);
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
            failure = CheckpointManifestFailure.None;
            return true;
        }
    }
}
