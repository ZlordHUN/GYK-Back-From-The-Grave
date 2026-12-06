using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Owns the private read-only handle of a reverified stage, not a committed
    /// campaign or replication receipt. Dispose after its consumers have finished.
    /// The store never mutates this file; exclusive sharing is cooperative custody,
    /// not protection against hostile filesystem writers or power loss.
    /// </summary>
    public sealed class CheckpointStagedCandidate : IDisposable
    {
        private readonly object gate = new object();
        private readonly long[] offsets;
        private Stream stream;

        internal CheckpointStagedCandidate(Guid stageId, CheckpointManifest manifest,
            CampaignRevisionReference reference, Stream ownedStream, long contentOffset)
        {
            StageId = stageId;
            Manifest = manifest;
            Reference = reference;
            stream = ownedStream;
            offsets = new long[manifest.ComponentCount];
            long offset = contentOffset;
            for (int i = 0; i < offsets.Length; i++)
            {
                offsets[i] = offset;
                offset = checked(offset + (long)manifest.GetComponent(i).Blob.ByteLength);
            }
        }

        public Guid StageId { get; }
        public CheckpointManifest Manifest { get; }
        public CampaignRevisionReference Reference { get; }

        internal long ContainerLength
        {
            get
            {
                lock (gate)
                {
                    RequireOpen();
                    return stream.Length;
                }
            }
        }

        internal bool HasExactContainerLength(long expectedLength)
        {
            lock (gate)
            {
                RequireOpen();
                return stream.Length == expectedLength &&
                    stream.Seek(expectedLength, SeekOrigin.Begin) == expectedLength &&
                    stream.ReadByte() == -1;
            }
        }

        /// <summary>
        /// Opens an independent bounded, read-only, non-seekable view. Disposing
        /// the view does not dispose this candidate. Only an exact manifest role,
        /// owner and blob descriptor may be read; filenames are never accepted.
        /// </summary>
        public Stream OpenComponentRead(CheckpointComponentReference component)
        {
            lock (gate)
            {
                RequireOpen();
                if (component != null)
                    for (int i = 0; i < offsets.Length; i++)
                    {
                        var expected = Manifest.GetComponent(i);
                        if (component.Kind == expected.Kind && component.SteamId == expected.SteamId &&
                            expected.Blob.Equals(component.Blob))
                            return new ComponentReader(this, offsets[i], (long)expected.Blob.ByteLength);
                    }
                throw new ArgumentException("Component does not belong to this checkpoint.", nameof(component));
            }
        }

        /// <summary>
        /// Opens an independent bounded, read-only, non-seekable view of the whole
        /// verified container, from byte zero, bounded by the length observed when
        /// the view was created. Disposing the view does not dispose this candidate.
        /// This is the exact byte image of the staged checkpoint, not a commitment:
        /// only a published head names a committed revision.
        /// </summary>
        public Stream OpenContainerRead()
        {
            lock (gate)
            {
                RequireOpen();
                return new ComponentReader(this, 0, stream.Length);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                var owned = stream;
                stream = null;
                // Invalidate all views even if closing the OS handle fails.
                if (owned != null) owned.Dispose();
            }
        }

        private void RequireOpen()
        {
            if (stream == null) throw new ObjectDisposedException(nameof(CheckpointStagedCandidate));
        }

        private sealed class ComponentReader : Stream
        {
            private readonly CheckpointStagedCandidate owner;
            private readonly long start;
            private readonly long length;
            private long position;
            private bool disposed;

            internal ComponentReader(CheckpointStagedCandidate owner, long start, long length)
            {
                this.owner = owner;
                this.start = start;
                this.length = length;
            }

            public override bool CanRead
            {
                get { lock (owner.gate) return !disposed && owner.stream != null; }
            }
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (buffer == null) throw new ArgumentNullException(nameof(buffer));
                if (offset < 0 || count < 0 || offset > buffer.Length - count)
                    throw new ArgumentOutOfRangeException();
                lock (owner.gate)
                {
                    if (disposed) throw new ObjectDisposedException(nameof(ComponentReader));
                    owner.RequireOpen();
                    int requested = (int)Math.Min((long)count, length - position);
                    if (requested == 0) return 0;
                    long absolute = checked(start + position);
                    if (owner.stream.Seek(absolute, SeekOrigin.Begin) != absolute)
                        throw new IOException("Stage seek failed.");
                    int read = owner.stream.Read(buffer, offset, requested);
                    if (read < 0 || read > requested)
                        throw new IOException("Invalid stage read count.");
                    position += read;
                    return read;
                }
            }

            protected override void Dispose(bool disposing)
            {
                lock (owner.gate) disposed = true;
                base.Dispose(disposing);
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
