using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Immutable field snapshot of the exact initial GameSave root. The map
    /// child is grafted from the separately admitted private map snapshot;
    /// this routine never reads GameSave.map from the live source.
    /// </summary>
    internal sealed class NativeBootstrapInitialGameSaveSnapshot
    {
        private readonly NativeBootstrapMapFieldSnapshot.Node root;

        private NativeBootstrapInitialGameSaveSnapshot(
            NativeBootstrapMapFieldSnapshot.Node immutableRoot)
        {
            root = immutableRoot;
        }

        internal NativeBootstrapMapFieldSnapshot.Node Root => root;

        internal static bool TryCreate(GameSave save,
            NativeBootstrapMapFieldSnapshot admittedMap,
            out NativeBootstrapInitialGameSaveSnapshot snapshot,
            out string error)
        {
            snapshot = null;
            if (!NativeBootstrapMapFieldSnapshot.TryCreateInitialGameSaveRoot(
                    save, admittedMap,
                    out NativeBootstrapMapFieldSnapshot.Node root, out error) ||
                root == null)
                return false;
            snapshot = new NativeBootstrapInitialGameSaveSnapshot(root);
            error = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// Private bounded full-frame bytes for the initial-only GameSave writer
    /// boundary. The byte array is never exposed directly.
    /// </summary>
    internal sealed class NativeBootstrapInitialGameSaveBinary
    {
        private readonly byte[] bytes;

        private NativeBootstrapInitialGameSaveBinary(byte[] encoded)
        {
            bytes = (byte[])encoded.Clone();
        }

        internal int Length => bytes.Length;

        internal byte[] CopyBytes() => (byte[])bytes.Clone();

        internal static bool TryCreate(
            NativeBootstrapInitialGameSaveSnapshot snapshot,
            NativeSerializerInitialGameSaveProfile profile,
            out NativeBootstrapInitialGameSaveBinary frame, out string error)
        {
            frame = null;
            error = "the initial GameSave frame requires a privately probed root profile";
            if (snapshot == null || profile == null ||
                !profile.IsCurrentSerializer() ||
                !NativeBootstrapMapBinaryFragment.TryEncodeInitialGameSaveFrame(
                    snapshot, profile.CopyPreflightProfile(), out byte[] encoded,
                    out error) || encoded == null)
                return false;
            frame = new NativeBootstrapInitialGameSaveBinary(encoded);
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Detached code-owned serializer probe path. This method is internal
        /// to the profile proof and never accepts live/peer-owned save content.
        /// </summary>
        internal static bool TryCreateProbeFrame(GameSave codeOwnedFixture,
            NativeSaveBinaryPreflight.Profile detachedCandidate,
            out byte[] encoded, out string error)
        {
            encoded = null;
            error = "the detached initial GameSave encoder fixture was not admitted";
            if (codeOwnedFixture == null ||
                codeOwnedFixture.GetType() != typeof(GameSave) ||
                detachedCandidate == null)
                return false;

            if (!NativeBootstrapMapFieldSnapshot.TryCreate(codeOwnedFixture.map,
                    out NativeBootstrapMapFieldSnapshot map, out error) || map == null ||
                !NativeBootstrapInitialGameSaveSnapshot.TryCreate(codeOwnedFixture,
                    map, out NativeBootstrapInitialGameSaveSnapshot snapshot,
                    out error))
                return false;
            return NativeBootstrapMapBinaryFragment.TryEncodeInitialGameSaveFrame(
                snapshot, detachedCandidate, out encoded, out error);
        }
    }

    /// <summary>Explicit root-specific entrypoint for detached serializer proof.</summary>
    internal static class NativeSerializerInitialGameSaveProfileProbe
    {
        internal static bool TryProbe(Func<bool> ownerFence,
            out NativeSerializerInitialGameSaveProfile profile,
            out string error) => NativeSerializerInitialGameSaveProfile.TryProbe(
                ownerFence, out profile, out error);

        internal static bool TryProbeH1(Func<bool> ownerFence,
            NativeBootstrapH1SerializerClosureReceipt exactClosure,
            out NativeSerializerInitialGameSaveProfile profile,
            out string error) => NativeSerializerInitialGameSaveProfile.TryProbeH1(
                ownerFence, exactClosure, out profile, out error);
    }
}
