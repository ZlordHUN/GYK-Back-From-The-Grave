using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>A member's dismantling work on a shared timed removal, to the host (combat sub-type 32).</summary>
    internal struct DismantleDeltaFrame
    {
        internal long Uid;
        internal uint Incarnation;
        /// <summary>The member's own work sequence for this removal's deltas (summed once per sequence).</summary>
        internal uint WorkSequence;
        /// <summary>The fraction of the removal craft this work adds, from the member's own tool and energy.</summary>
        internal float Amount;
    }

    /// <summary>The host's removal state and summed progress, to all peers (combat sub-type 33).</summary>
    internal struct DismantleStateFrame
    {
        internal long Uid;
        internal uint Incarnation;
        /// <summary>RemovalWorkFrameCodec.StateDismantling or StateCancelled.</summary>
        internal byte State;
        /// <summary>The host's progress of the removal craft, in [0, 1] before completion.</summary>
        internal float Progress;
        internal List<RemovalContributor> Contributors;
    }

    /// <summary>
    /// The byte layouts of the timed removal frames (decision 107, protocol revision 66). Each body starts with its
    /// own version byte; decoding needs the exact length, so a trailing byte or a short body is refused.
    /// </summary>
    internal static class RemovalWorkFrameCodec
    {
        internal const byte DeltaVersion = 1;
        internal const byte StateVersion = 1;
        internal const byte StateDismantling = 1;
        internal const byte StateCancelled = 2;
        internal const int MaximumContributors = 8;
        internal const int DeltaBytes = 1 + 8 + 4 + 4 + 4;
        private const int StateHeaderBytes = 1 + 8 + 4 + 1 + 4 + 1;
        private const int ContributorBytes = 8 + 4;

        internal static bool TryEncodeDelta(DismantleDeltaFrame frame, out byte[] bytes)
        {
            bytes = null;
            if (frame.Uid <= 0L || frame.Incarnation == 0U || frame.WorkSequence == 0U ||
                !(frame.Amount > 0f) || frame.Amount > RemovalWorkSum.MaximumAmount)
                return false;
            using (var stream = new MemoryStream(DeltaBytes))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(DeltaVersion);
                writer.Write(frame.Uid);
                writer.Write(frame.Incarnation);
                writer.Write(frame.WorkSequence);
                writer.Write(frame.Amount);
                writer.Flush();
                bytes = stream.ToArray();
            }
            return true;
        }

        internal static bool TryDecodeDelta(byte[] bytes, out DismantleDeltaFrame frame)
        {
            frame = default(DismantleDeltaFrame);
            if (bytes == null || bytes.Length != DeltaBytes) return false;
            using (var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8))
            {
                if (reader.ReadByte() != DeltaVersion) return false;
                frame.Uid = reader.ReadInt64();
                frame.Incarnation = reader.ReadUInt32();
                frame.WorkSequence = reader.ReadUInt32();
                frame.Amount = reader.ReadSingle();
            }
            return frame.Uid > 0L && frame.Incarnation != 0U && frame.WorkSequence != 0U &&
                frame.Amount > 0f && frame.Amount <= RemovalWorkSum.MaximumAmount && !float.IsNaN(frame.Amount);
        }

        internal static bool TryEncodeState(DismantleStateFrame frame, out byte[] bytes)
        {
            bytes = null;
            if (frame.Uid <= 0L || frame.Incarnation == 0U ||
                (frame.State != StateDismantling && frame.State != StateCancelled) ||
                !(frame.Progress >= 0f) || float.IsInfinity(frame.Progress) ||
                frame.Contributors == null || frame.Contributors.Count > MaximumContributors)
                return false;
            using (var stream = new MemoryStream(StateHeaderBytes + ContributorBytes * frame.Contributors.Count))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(StateVersion);
                writer.Write(frame.Uid);
                writer.Write(frame.Incarnation);
                writer.Write(frame.State);
                writer.Write(frame.Progress);
                writer.Write((byte)frame.Contributors.Count);
                foreach (RemovalContributor contributor in frame.Contributors)
                {
                    writer.Write(contributor.SteamId);
                    writer.Write(contributor.LastSequence);
                }
                writer.Flush();
                bytes = stream.ToArray();
            }
            return true;
        }

        internal static bool TryDecodeState(byte[] bytes, out DismantleStateFrame frame)
        {
            frame = default(DismantleStateFrame);
            if (bytes == null || bytes.Length < StateHeaderBytes) return false;
            using (var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8))
            {
                if (reader.ReadByte() != StateVersion) return false;
                frame.Uid = reader.ReadInt64();
                frame.Incarnation = reader.ReadUInt32();
                frame.State = reader.ReadByte();
                frame.Progress = reader.ReadSingle();
                int count = reader.ReadByte();
                if (count > MaximumContributors || bytes.Length != StateHeaderBytes + ContributorBytes * count)
                    return false;
                frame.Contributors = new List<RemovalContributor>(count);
                for (int i = 0; i < count; i++)
                {
                    frame.Contributors.Add(new RemovalContributor
                    {
                        SteamId = reader.ReadUInt64(),
                        LastSequence = reader.ReadUInt32()
                    });
                }
            }
            return frame.Uid > 0L && frame.Incarnation != 0U &&
                (frame.State == StateDismantling || frame.State == StateCancelled) &&
                frame.Progress >= 0f && !float.IsNaN(frame.Progress) && !float.IsInfinity(frame.Progress);
        }
    }
}
