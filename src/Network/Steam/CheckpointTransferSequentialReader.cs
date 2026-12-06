using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>Exact host-worker cancellation identity for one bounded read operation.</summary>
    internal sealed class CheckpointTransferWorkTicket
    {
        private int cancelled;
        internal bool IsCancelled => Thread.VolatileRead(ref cancelled) != 0;
        internal void Cancel() => Interlocked.Exchange(ref cancelled, 1);
    }

    /// <summary>
    /// Reads one already-verified container through a bounded sequential view.
    /// It never asks the stream for Length, Position or Seek; the immutable length
    /// comes from the snapshot that owned the view.
    /// </summary>
    internal sealed class CheckpointTransferSequentialReader : IDisposable
    {
        private Stream stream;

        internal CheckpointTransferSequentialReader(Stream ownedStream, long expectedLength)
        {
            if (ownedStream == null) throw new ArgumentNullException(nameof(ownedStream));
            if (!ownedStream.CanRead) throw new ArgumentException("The container view is not readable.", nameof(ownedStream));
            if (expectedLength <= 0 ||
                (ulong)expectedLength > CheckpointTransferMessageCodec.MaximumContainerBytes)
                throw new ArgumentOutOfRangeException(nameof(expectedLength));
            stream = ownedStream;
            Length = expectedLength;
        }

        internal long Length { get; }
        internal long Position { get; private set; }

        internal static bool TryComputeDigest(Stream stream, long expectedLength,
            CheckpointTransferWorkTicket ticket, out byte[] digest,
            out long actualLength, out bool cancelled)
        {
            digest = null;
            actualLength = 0;
            cancelled = false;
            if (stream == null || !stream.CanRead || ticket == null ||
                expectedLength <= 0 ||
                (ulong)expectedLength > CheckpointTransferMessageCodec.MaximumContainerBytes)
                return false;
            using (SHA256 sha = SHA256.Create())
            {
                byte[] buffer = new byte[CheckpointTransferMessageCodec.MaximumChunkBytes];
                while (true)
                {
                    if (ticket.IsCancelled)
                    {
                        cancelled = true;
                        return false;
                    }
                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (ticket.IsCancelled)
                    {
                        cancelled = true;
                        return false;
                    }
                    if (read == 0) break;
                    actualLength = checked(actualLength + read);
                    if (actualLength > expectedLength) return false;
                    sha.TransformBlock(buffer, 0, read, buffer, 0);
                }
                if (actualLength != expectedLength) return false;
                sha.TransformFinalBlock(new byte[0], 0, 0);
                digest = sha.Hash;
                return digest != null && digest.Length == 32;
            }
        }

        internal bool TryReadChunk(long expectedOffset,
            CheckpointTransferWorkTicket ticket, out byte[] bytes)
        {
            bytes = null;
            if (ticket == null || ticket.IsCancelled || stream == null ||
                expectedOffset != Position || Position < 0 ||
                Position >= Length) return false;

            int wanted = (int)Math.Min(
                CheckpointTransferMessageCodec.MaximumChunkBytes, Length - Position);
            byte[] buffer = new byte[wanted];
            int readTotal = 0;
            while (readTotal < wanted)
            {
                if (ticket.IsCancelled) return false;
                int read = stream.Read(buffer, readTotal, wanted - readTotal);
                if (read <= 0) return false;
                readTotal += read;
            }
            Position = checked(Position + wanted);
            bytes = buffer;
            return true;
        }

        public void Dispose()
        {
            Stream owned = stream;
            stream = null;
            owned?.Dispose();
        }
    }
}
